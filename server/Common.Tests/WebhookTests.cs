using System.Net;
using System.Text.Json;
using VRCX.Common.Features.Accounts;
using VRCX.Common.Features.Notifications.Webhooks;
using VRCX.Common.Problems;
using VRCX.Common.Services.Sessions;

namespace VRCX.Common.Tests;

// The owner's webhook: where the server may post (an address typed into the web client, posted to
// from inside the server's network), what is shown of the address, and the two message shapes.
// Addresses here are literals; nothing is resolved.
public class WebhookTests
{
    private static readonly Uri Https = new("https://hooks.test/in");
    private static readonly Uri Http = new("http://hooks.test/in");

    [Test]
    [Arguments("127.0.0.1", WebhookAddressKind.Private)]
    [Arguments("127.8.9.10", WebhookAddressKind.Private)]
    [Arguments("10.0.0.5", WebhookAddressKind.Private)]
    [Arguments("172.16.0.1", WebhookAddressKind.Private)]
    [Arguments("172.31.255.254", WebhookAddressKind.Private)]
    [Arguments("192.168.1.20", WebhookAddressKind.Private)]
    [Arguments("100.64.0.1", WebhookAddressKind.Private)]
    [Arguments("::1", WebhookAddressKind.Private)]
    [Arguments("fd12:3456:789a::1", WebhookAddressKind.Private)]
    [Arguments("::ffff:10.0.0.5", WebhookAddressKind.Private)]
    [Arguments("::ffff:127.0.0.1", WebhookAddressKind.Private)]
    [Arguments("64:ff9b::a00:5", WebhookAddressKind.Private)]
    [Arguments("2002:a00:5::1", WebhookAddressKind.Private)]
    [Arguments("169.254.169.254", WebhookAddressKind.Forbidden)]
    [Arguments("169.254.0.1", WebhookAddressKind.Forbidden)]
    [Arguments("::ffff:169.254.169.254", WebhookAddressKind.Forbidden)]
    [Arguments("64:ff9b::a9fe:a9fe", WebhookAddressKind.Forbidden)]
    [Arguments("fd00:ec2::254", WebhookAddressKind.Forbidden)]
    [Arguments("fe80::1", WebhookAddressKind.Forbidden)]
    [Arguments("fec0::1", WebhookAddressKind.Forbidden)]
    [Arguments("ff02::1", WebhookAddressKind.Forbidden)]
    [Arguments("0.0.0.0", WebhookAddressKind.Forbidden)]
    [Arguments("::", WebhookAddressKind.Forbidden)]
    [Arguments("::8.8.8.8", WebhookAddressKind.Forbidden)]
    [Arguments("192.0.0.192", WebhookAddressKind.Forbidden)]
    [Arguments("198.18.0.1", WebhookAddressKind.Forbidden)]
    [Arguments("224.0.0.1", WebhookAddressKind.Forbidden)]
    [Arguments("255.255.255.255", WebhookAddressKind.Forbidden)]
    [Arguments("8.8.8.8", WebhookAddressKind.Public)]
    [Arguments("172.32.0.1", WebhookAddressKind.Public)]
    [Arguments("172.15.0.1", WebhookAddressKind.Public)]
    [Arguments("100.128.0.1", WebhookAddressKind.Public)]
    [Arguments("192.169.0.1", WebhookAddressKind.Public)]
    [Arguments("162.159.128.233", WebhookAddressKind.Public)]
    [Arguments("2606:4700::6810:1", WebhookAddressKind.Public)]
    [Arguments("::ffff:8.8.8.8", WebhookAddressKind.Public)]
    public async Task An_address_is_public_private_or_never_posted_to(string address, WebhookAddressKind kind)
    {
        await Assert.That(WebhookAddressPolicy.Classify(IPAddress.Parse(address))).IsEqualTo(kind);
    }

    [Test]
    public async Task By_default_only_public_addresses_over_https_pass()
    {
        await Assert.That(WebhookAddressPolicy.Check(Https, [IPAddress.Parse("8.8.8.8")], allowPrivate: false)).IsNull();
        await Assert.That(WebhookAddressPolicy.Check(Https, [IPAddress.Parse("10.0.0.5")], allowPrivate: false)).IsNotNull();
        await Assert.That(WebhookAddressPolicy.Check(Https, [IPAddress.Parse("127.0.0.1")], allowPrivate: false)).IsNotNull();
        await Assert.That(WebhookAddressPolicy.Check(Https, [IPAddress.Parse("169.254.169.254")], allowPrivate: false)).IsNotNull();
        await Assert.That(WebhookAddressPolicy.Check(Https, [], allowPrivate: false)).IsNotNull();
    }

    [Test]
    public async Task One_internal_address_among_a_names_addresses_refuses_the_name()
    {
        IPAddress[] mixed = [IPAddress.Parse("8.8.8.8"), IPAddress.Parse("192.168.1.20")];

        await Assert.That(WebhookAddressPolicy.Check(Https, mixed, allowPrivate: false)).IsNotNull();
    }

    [Test]
    public async Task The_server_option_lets_private_addresses_in_but_never_link_local_or_metadata()
    {
        await Assert.That(WebhookAddressPolicy.Check(Https, [IPAddress.Parse("192.168.1.20")], allowPrivate: true)).IsNull();
        await Assert.That(WebhookAddressPolicy.Check(Http, [IPAddress.Parse("127.0.0.1")], allowPrivate: true)).IsNull();
        await Assert.That(WebhookAddressPolicy.Check(Https, [IPAddress.Parse("169.254.169.254")], allowPrivate: true)).IsNotNull();
        await Assert.That(WebhookAddressPolicy.Check(Https, [IPAddress.Parse("fe80::1")], allowPrivate: true)).IsNotNull();
        // Plain http stays off the internet even then.
        await Assert.That(WebhookAddressPolicy.Check(Http, [IPAddress.Parse("8.8.8.8")], allowPrivate: true)).IsNotNull();
        await Assert.That(WebhookAddressPolicy.Check(Http, [IPAddress.Parse("10.0.0.5"), IPAddress.Parse("8.8.8.8")], allowPrivate: true)).IsNotNull();
    }

    private static string Outcome(string? url, bool allowPrivate = false) => WebhookAddressPolicy.Parse(url, allowPrivate) switch
    {
        VrcxProblem problem => "refused " + problem.Type,
        Uri uri => uri.AbsoluteUri,
    };

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("not a url")]
    [Arguments("/relative/path")]
    [Arguments("http://hooks.test/in")]
    [Arguments("ftp://hooks.test/in")]
    [Arguments("file:///etc/passwd")]
    [Arguments("https://user:pass@hooks.test/in")]
    [Arguments("https://user@hooks.test/in")]
    [Arguments("https://127.0.0.1/in")]
    [Arguments("https://10.0.0.5:8443/in")]
    [Arguments("https://192.168.1.20/in")]
    [Arguments("https://169.254.169.254/latest/meta-data/")]
    [Arguments("https://[::1]/in")]
    [Arguments("https://[fe80::1]/in")]
    [Arguments("https://[::ffff:10.0.0.5]/in")]
    [Arguments("https://0x7f.0.0.1/in")]
    [Arguments("https://2130706433/in")]
    [Arguments("https://0177.0.0.1/in")]
    public async Task An_address_of_the_wrong_form_is_refused_before_anything_is_stored(string url)
    {
        await Assert.That(Outcome(url)).IsEqualTo("refused Webhook.InvalidUrl");
    }

    [Test]
    public async Task An_https_address_on_the_internet_is_taken_as_typed()
    {
        await Assert.That(Outcome("  https://discord.com/api/webhooks/123/abc  ")).IsEqualTo("https://discord.com/api/webhooks/123/abc");
        await Assert.That(Outcome("https://8.8.8.8/in")).IsEqualTo("https://8.8.8.8/in");
        await Assert.That(Outcome(new string('a', 10) + "://x")).IsEqualTo("refused Webhook.InvalidUrl");
        await Assert.That(Outcome("https://hooks.test/" + new string('a', WebhookAddressPolicy.MaxUrlLength))).IsEqualTo("refused Webhook.InvalidUrl");
    }

    [Test]
    public async Task With_the_server_option_http_and_private_literals_are_taken_but_not_metadata()
    {
        await Assert.That(Outcome("http://192.168.1.20:8080/in", allowPrivate: true)).IsEqualTo("http://192.168.1.20:8080/in");
        await Assert.That(Outcome("http://localhost:8080/in", allowPrivate: true)).IsEqualTo("http://localhost:8080/in");
        await Assert.That(Outcome("http://169.254.169.254/latest", allowPrivate: true)).IsEqualTo("refused Webhook.InvalidUrl");
        await Assert.That(Outcome("http://8.8.8.8/in", allowPrivate: true)).IsEqualTo("refused Webhook.InvalidUrl");
    }

    [Test]
    public async Task The_mask_shows_the_host_and_the_last_four_characters_only()
    {
        var url = new Uri("https://discord.com/api/webhooks/123456789012345678/s3cr3t-token-value-WxYz");

        var masked = WebhookAddressPolicy.Mask(url);

        await Assert.That(masked).IsEqualTo("discord.com/...WxYz");
        await Assert.That(masked).DoesNotContain("s3cr3t").And.DoesNotContain("123456789012345678");
        // Four characters of a short path would be most of it.
        await Assert.That(WebhookAddressPolicy.Mask(new Uri("https://hooks.test/abcdef"))).IsEqualTo("hooks.test/...");
        await Assert.That(WebhookAddressPolicy.Mask(new Uri("https://hooks.test/"))).IsEqualTo("hooks.test");
    }

    private static readonly WebhookMessage Message = new("session_lost", "Title here", "Text here", WebhookSeverity.Error, new DateTimeOffset(2026, 11, 25, 12, 0, 0, TimeSpan.Zero))
    {
        Fields = [new WebhookField("Account", "Tester @everyone"), new WebhookField("Reason", "needs_two_factor")],
    };

    [Test]
    public async Task The_plain_format_is_a_small_document_a_script_can_switch_on()
    {
        var json = JsonDocument.Parse(WebhookFormats.Render(WebhookFormats.Plain, Message)).RootElement;

        await Assert.That(json.GetProperty("event").GetString()).IsEqualTo("session_lost");
        await Assert.That(json.GetProperty("title").GetString()).IsEqualTo("Title here");
        await Assert.That(json.GetProperty("text").GetString()).IsEqualTo("Text here");
        await Assert.That(json.GetProperty("severity").GetString()).IsEqualTo("error");
        await Assert.That(json.GetProperty("at").GetDateTimeOffset()).IsEqualTo(Message.At);
        await Assert.That(json.GetProperty("fields")[1].GetProperty("name").GetString()).IsEqualTo("Reason");
        await Assert.That(json.GetProperty("fields")[1].GetProperty("value").GetString()).IsEqualTo("needs_two_factor");
    }

    [Test]
    public async Task The_discord_format_is_one_embed_within_discords_limits_that_mentions_nobody()
    {
        var longMessage = Message with
        {
            Title = new string('t', 400),
            Text = new string('x', 5000),
            Fields = [.. Enumerable.Range(0, 30).Select(i => new WebhookField("Field " + i, new string('v', 2000)))],
        };

        var json = JsonDocument.Parse(WebhookFormats.Render(WebhookFormats.Discord, longMessage)).RootElement;
        var embed = json.GetProperty("embeds")[0];

        await Assert.That(json.GetProperty("embeds").GetArrayLength()).IsEqualTo(1);
        await Assert.That(json.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength()).IsEqualTo(0);
        await Assert.That(embed.GetProperty("title").GetString()!.Length).IsEqualTo(256);
        await Assert.That(embed.GetProperty("description").GetString()!.Length).IsEqualTo(4096);
        await Assert.That(embed.GetProperty("fields").GetArrayLength()).IsEqualTo(25);
        await Assert.That(embed.GetProperty("fields")[0].GetProperty("value").GetString()!.Length).IsEqualTo(1024);
        await Assert.That(embed.GetProperty("color").GetInt32()).IsEqualTo(0xE74C3C);
        await Assert.That(embed.GetProperty("timestamp").GetDateTimeOffset()).IsEqualTo(Message.At);
    }

    [Test]
    public async Task An_unknown_format_is_not_a_format()
    {
        await Assert.That(WebhookFormats.IsKnown("discord")).IsTrue();
        await Assert.That(WebhookFormats.IsKnown("plain")).IsTrue();
        await Assert.That(WebhookFormats.IsKnown("slack")).IsFalse();
        await Assert.That(WebhookFormats.IsKnown(null)).IsFalse();
    }

    [Test]
    public async Task Every_automatic_login_outcome_but_success_and_busy_has_a_reason_with_words_for_the_owner()
    {
        foreach (var outcome in Enum.GetValues<AutoLoginOutcome>())
        {
            var reason = SessionLostReason.Of(outcome);
            if (outcome is AutoLoginOutcome.Success or AutoLoginOutcome.Busy)
            {
                await Assert.That(reason).IsNull();
                continue;
            }
            await Assert.That(reason).IsNotNull();
            var (why, toDo) = SessionAlerts.Explain(reason!);
            await Assert.That(why).IsNotEmpty();
            await Assert.That(toDo).IsNotEmpty();
        }
        // What only the owner can repair says to log in again.
        foreach (var reason in new[] { SessionLostReason.NeedsTwoFactor, SessionLostReason.PasswordRefused, SessionLostReason.NoSavedPassword, SessionLostReason.PrimaryPassword })
            await Assert.That(SessionAlerts.Explain(reason).ToDo).Contains("log this account in again");
        await Assert.That(SessionAlerts.Explain(SessionLostReason.NeedsTwoFactor).Why).Contains("two-factor code");
        await Assert.That(SessionAlerts.Explain(SessionLostReason.PasswordRefused).Why).Contains("refused the saved password");
        await Assert.That(SessionAlerts.Explain(SessionLostReason.NoSavedPassword).Why).Contains("No password is saved");
    }
}
