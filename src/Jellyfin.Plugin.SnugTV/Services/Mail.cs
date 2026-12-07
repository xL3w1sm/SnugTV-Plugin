using System.Net;
using System.Net.Http.Json;
using System.Net.Mail;
using Jellyfin.Plugin.SnugTV.Configuration;
using MediaBrowser.Controller.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SnugTV.Services;

public record MailContent(string Title, string[] Lines, (string Label, string Url)? Button = null, string? Code = null, string? Footer = null);

/// <summary>House emails (invites, sign-in codes, email changes, resets) through Resend or plain SMTP.</summary>
public class Mail
{
    private readonly IHttpClientFactory _http;
    private readonly IServerConfigurationManager _server;
    private readonly ILogger<Mail> _log;

    public Mail(IHttpClientFactory http, IServerConfigurationManager server, ILogger<Mail> log)
    {
        _http = http;
        _server = server;
        _log = log;
    }

    private static PluginConfiguration C => Plugin.Instance!.Configuration;

    public bool Enabled => !string.IsNullOrWhiteSpace(C.MailFrom) && C.MailProvider switch
    {
        "resend" => !string.IsNullOrWhiteSpace(C.ResendApiKey),
        "smtp" => !string.IsNullOrWhiteSpace(C.SmtpHost),
        _ => false,
    };

    /// <summary>What the server is called in the apps and emails: the name the admin picked, else the Jellyfin server name.</summary>
    public string Brand => !string.IsNullOrWhiteSpace(C.Brand) ? C.Brand.Trim()
        : !string.IsNullOrWhiteSpace(_server.Configuration.ServerName) ? _server.Configuration.ServerName
        : "SnugTV";

    private static string Esc(string s) => WebUtility.HtmlEncode(s);

    private (string Html, string Text) Layout(MailContent m)
    {
        var p = string.Concat(m.Lines.Select(t => $"<p style=\"margin:0 0 14px;font-size:16px;line-height:1.5;color:#d6d6de\">{Esc(t)}</p>"));
        var code = m.Code is null ? string.Empty : $"<tr><td style=\"padding:8px 0 22px\"><div style=\"display:inline-block;background:#fff;color:#000;font-size:34px;font-weight:900;letter-spacing:8px;padding:14px 22px;border-radius:6px;box-shadow:6px 6px 0 #FF2E88\">{Esc(m.Code)}</div></td></tr>";
        var button = m.Button is not { } b ? string.Empty
            : $"<tr><td style=\"padding:8px 0 22px\"><a href=\"{Esc(b.Url)}\" style=\"display:inline-block;background:#fff;color:#000;text-decoration:none;font-weight:800;font-size:16px;padding:14px 26px;border-radius:6px;box-shadow:6px 6px 0 #FF2E88\">{Esc(b.Label)}</a></td></tr>"
              + $"<tr><td style=\"font-size:12px;color:#8a8a96;padding-bottom:18px;word-break:break-all\">Or open this link: {Esc(b.Url)}</td></tr>";
        var footer = m.Footer ?? "If you weren't expecting this, you can ignore it.";
        var html = "<!doctype html><html><body style=\"margin:0;background:#0b0b10;font-family:-apple-system,Segoe UI,Roboto,Helvetica,Arial,sans-serif\">"
            + "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"background:#0b0b10;padding:32px 16px\"><tr><td align=\"center\">"
            + "<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" style=\"max-width:480px\">"
            + $"<tr><td style=\"padding-bottom:28px;font-size:22px;font-weight:900;color:#fff;letter-spacing:-0.5px\">{Esc(Brand)}<span style=\"color:#FF2E88\">.</span></td></tr>"
            + $"<tr><td style=\"font-size:30px;font-weight:900;color:#fff;letter-spacing:-0.8px;padding-bottom:16px\">{Esc(m.Title)}</td></tr>"
            + $"<tr><td>{p}</td></tr>{code}{button}"
            + $"<tr><td style=\"font-size:12px;color:#8a8a96;border-top:1px solid #23232c;padding-top:16px\">{Esc(footer)}</td></tr>"
            + "</table></td></tr></table></body></html>";
        var text = string.Join('\n', new[] { m.Title, string.Empty }.Concat(m.Lines)
            .Append(m.Code is null ? string.Empty : $"\nCode: {m.Code}")
            .Append(m.Button is { } bb ? $"\n{bb.Label}: {bb.Url}" : string.Empty)
            .Append(string.Empty).Append(footer));
        return (html, text);
    }

    public async Task Send(string to, string subject, MailContent m)
    {
        if (!Enabled)
        {
            throw new SnugError(503, "Email isn't set up on the server");
        }

        var (html, text) = Layout(m);
        try
        {
            if (C.MailProvider == "resend")
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.resend.com/emails")
                {
                    Content = JsonContent.Create(new { from = C.MailFrom, to = new[] { to }, subject, html, text }),
                };
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", C.ResendApiKey);
                using var res = await _http.CreateClient().SendAsync(req).ConfigureAwait(false);
                if (!res.IsSuccessStatusCode)
                {
                    var body = await res.Content.ReadAsStringAsync().ConfigureAwait(false);
                    _log.LogError("SnugTV mail failed {Status} {Body}", (int)res.StatusCode, body.Length > 300 ? body[..300] : body);
                    throw new SnugError(502, "Couldn't send the email. Try again in a minute.");
                }
            }
            else
            {
#pragma warning disable SYSLIB0014
                using var smtp = new SmtpClient(C.SmtpHost, C.SmtpPort) { EnableSsl = C.SmtpSsl };
                if (!string.IsNullOrEmpty(C.SmtpUser))
                {
                    smtp.Credentials = new NetworkCredential(C.SmtpUser, C.SmtpPassword);
                }

                // Plain text first and HTML last: mail apps show the last part they understand.
                using var msg = new MailMessage { From = new MailAddress(C.MailFrom), Subject = subject };
                msg.To.Add(to);
                msg.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(text, System.Text.Encoding.UTF8, "text/plain"));
                msg.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(html, System.Text.Encoding.UTF8, "text/html"));
                await smtp.SendMailAsync(msg).ConfigureAwait(false);
#pragma warning restore SYSLIB0014
            }
        }
        catch (SnugError)
        {
            throw;
        }
        catch (Exception e)
        {
            _log.LogError(e, "SnugTV mail failed");
            throw new SnugError(502, "Couldn't send the email. Try again in a minute.");
        }
    }

    public MailContent Invite(string name, string url) => new(
        $"Your house on {Brand}",
        new[] { $"You've been invited to {Brand} as \"{name}\".", "Tap the button to pick a password, then add the people who live with you. Everyone signs in with this email and that password.", "The link works once and runs out in 7 days." },
        ("Set up your house", url));

    public MailContent Code(string code, string device) => new(
        "Your sign-in code",
        new[] { $"Someone is signing in to your {Brand} house on {device}.", "Type this code to finish. It runs out in 10 minutes." },
        Code: code,
        Footer: "If this wasn't you, change your house password. Nobody can get in without this code.");

    public MailContent ConfirmEmail(string url) => new(
        "Confirm your new email",
        new[] { $"Tap the button to use this address for your {Brand} house.", "The link runs out in 24 hours." },
        ("Confirm email", url));

    public MailContent EmailChanged(string newEmail) => new(
        "Your house email changed",
        new[] { $"Your {Brand} house now uses {newEmail}. Sign-in codes and resets go there from now on." },
        Footer: $"If this wasn't you, tell whoever runs {Brand} straight away.");

    public MailContent Reset(string url) => new(
        "Reset your house password",
        new[] { "Tap the button to pick a new password. Every device signed in to your house will be signed out.", "The link runs out in 1 hour." },
        ("Pick a new password", url));
}
