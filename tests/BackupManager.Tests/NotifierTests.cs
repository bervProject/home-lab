using System.Net;
using BackupManager.Core.Logging;
using BackupManager.Core.Notifications;
using BackupManager.Core.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace BackupManager.Tests;

public sealed class NotifierTests : IDisposable
{
    private readonly string _keyDir = Path.Combine(Path.GetTempPath(), "bm-keys-" + Guid.NewGuid().ToString("N"));
    private readonly ServiceProvider _sp;
    private readonly ISettingsStore _settings;
    private readonly SecretRegistry _secrets = new();
    private readonly FakeTimeProvider _clock = new();

    public NotifierTests()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISettingRepository>(new InMemorySettingRepository());
        services.AddBackupManagerSettings(_keyDir);
        _sp = services.BuildServiceProvider();
        _settings = _sp.GetRequiredService<ISettingsStore>();
    }

    public void Dispose()
    {
        _sp.Dispose();
        if (Directory.Exists(_keyDir)) Directory.Delete(_keyDir, true);
    }

    private Notifier Create(params INotificationProvider[] providers) =>
        new(providers, _settings, _secrets, _clock, Options.Create(new NotifierOptions { ThrottleInterval = TimeSpan.FromMinutes(10) }), NullLogger<Notifier>.Instance);

    private sealed class RecordingProvider(string name, bool configured = true, bool fail = false) : INotificationProvider
    {
        public List<AlertMessage> Sent { get; } = [];
        public string Name => name;
        public Task<bool> IsConfiguredAsync(CancellationToken ct) => Task.FromResult(configured);
        public Task SendAsync(AlertMessage alert, CancellationToken ct)
        {
            if (fail) throw new InvalidOperationException("boom");
            Sent.Add(alert);
            return Task.CompletedTask;
        }
    }

    private sealed class StubHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public List<(Uri Uri, string Body)> Requests { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.RequestUri!, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct)));
            return new HttpResponseMessage(status);
        }
    }

    [Fact]
    public async Task Failure_alert_names_rule_and_error_and_goes_to_every_configured_provider()
    {
        var a = new RecordingProvider("A");
        var b = new RecordingProvider("B");
        var off = new RecordingProvider("Off", configured: false);

        await Create(a, b, off).SendAsync(AlertMessage.JobFailed("Photos", "disk full"));

        Assert.Single(a.Sent);
        Assert.Single(b.Sent);
        Assert.Empty(off.Sent);
        Assert.Contains("Photos", a.Sent[0].Body);
        Assert.Contains("disk full", a.Sent[0].Body);
    }

    [Fact]
    public async Task Safety_stop_alert_names_rule_and_condition()
    {
        var p = new RecordingProvider("A");
        await Create(p).SendAsync(AlertMessage.SafetyStop("Docs", "root missing"));
        Assert.Contains("Docs", p.Sent[0].Body);
        Assert.Contains("root missing", p.Sent[0].Body);
    }

    [Fact]
    public async Task Success_alert_is_sent_only_when_enabled()
    {
        var p = new RecordingProvider("A");
        var notifier = Create(p);

        var disabled = await notifier.SendAsync(AlertMessage.JobSucceeded("R", "10 files"));
        Assert.Equal(NotificationStatus.Disabled, disabled.Status);
        Assert.Empty(p.Sent);

        await _settings.SetAsync(NotificationSettingKeys.SuccessAlerts, "true");
        await notifier.SendAsync(AlertMessage.JobSucceeded("R", "10 files"));
        Assert.Single(p.Sent);
    }

    [Fact]
    public async Task Identical_alerts_within_interval_are_sent_once_and_again_after_it()
    {
        var p = new RecordingProvider("A");
        var notifier = Create(p);
        var alert = AlertMessage.JobFailed("R", "err");

        await notifier.SendAsync(alert);
        _clock.Advance(TimeSpan.FromMinutes(9));
        var second = await notifier.SendAsync(alert);
        Assert.Equal(NotificationStatus.Throttled, second.Status);
        Assert.Single(p.Sent);

        _clock.Advance(TimeSpan.FromMinutes(1));
        await notifier.SendAsync(alert);
        Assert.Equal(2, p.Sent.Count);

        await notifier.SendAsync(AlertMessage.JobFailed("R", "different"));
        Assert.Equal(3, p.Sent.Count);
    }

    [Fact]
    public async Task Test_alert_is_never_throttled_and_reports_each_provider()
    {
        var ok = new RecordingProvider("Ok");
        var bad = new RecordingProvider("Bad", fail: true);
        var notifier = Create(ok, bad);

        await notifier.SendAsync(AlertMessage.Test());
        var result = await notifier.SendAsync(AlertMessage.Test());

        Assert.Equal(2, ok.Sent.Count);
        Assert.Contains(result.Providers, r => r.Provider == "Ok" && r.Outcome == ProviderOutcome.Delivered);
        Assert.Contains(result.Providers, r => r.Provider == "Bad" && r.Outcome == ProviderOutcome.Failed);
    }

    [Fact]
    public async Task Provider_failure_does_not_throw_and_does_not_block_other_providers()
    {
        var bad = new RecordingProvider("Bad", fail: true);
        var ok = new RecordingProvider("Ok");

        var result = await Create(bad, ok).SendAsync(AlertMessage.JobFailed("R", "e"));

        Assert.Single(ok.Sent);
        Assert.Equal(NotificationStatus.Sent, result.Status);
    }

    [Fact]
    public async Task Failed_delivery_does_not_throttle_the_next_attempt()
    {
        var bad = new RecordingProvider("Bad", fail: true);
        var notifier = Create(bad);
        var alert = AlertMessage.JobFailed("R", "e");

        await notifier.SendAsync(alert);
        var second = await notifier.SendAsync(alert);

        Assert.Equal(NotificationStatus.Sent, second.Status);
    }

    [Fact]
    public async Task Telegram_posts_to_bot_api_and_registers_token_as_secret()
    {
        await _settings.SetSecretAsync(NotificationSettingKeys.TelegramBotToken, "123:SECRET");
        await _settings.SetAsync(NotificationSettingKeys.TelegramChatId, "42");
        var handler = new StubHandler(HttpStatusCode.OK);
        var provider = new TelegramProvider(_settings, _secrets, new HttpClient(handler));

        Assert.True(await provider.IsConfiguredAsync(default));
        await provider.SendAsync(AlertMessage.Test(), default);

        Assert.Equal("https://api.telegram.org/bot123:SECRET/sendMessage", handler.Requests[0].Uri.ToString());
        Assert.Contains("\"chat_id\":\"42\"", handler.Requests[0].Body);
        Assert.True(_secrets.ContainsSecret("token=123:SECRET"));
        Assert.Equal("token=***", _secrets.Redact("token=123:SECRET"));
    }

    [Fact]
    public async Task Telegram_without_token_is_not_configured()
    {
        await _settings.SetAsync(NotificationSettingKeys.TelegramChatId, "42");
        var provider = new TelegramProvider(_settings, _secrets, new HttpClient(new StubHandler(HttpStatusCode.OK)));
        Assert.False(await provider.IsConfiguredAsync(default));
    }

    [Fact]
    public async Task Telegram_http_error_surfaces_as_failure_without_the_token()
    {
        await _settings.SetSecretAsync(NotificationSettingKeys.TelegramBotToken, "123:SECRET");
        await _settings.SetAsync(NotificationSettingKeys.TelegramChatId, "42");
        var provider = new TelegramProvider(_settings, _secrets, new HttpClient(new StubHandler(HttpStatusCode.Unauthorized)));

        var result = await Create(provider).SendAsync(AlertMessage.Test());

        var failure = Assert.Single(result.Providers);
        Assert.Equal(ProviderOutcome.Failed, failure.Outcome);
        Assert.DoesNotContain("SECRET", failure.Error);
    }

    private sealed class FakeSns : ISnsPublisher
    {
        public List<(string Topic, string Subject, string Message)> Published { get; } = [];
        public Task PublishAsync(string topicArn, string subject, string message, CancellationToken ct)
        {
            Published.Add((topicArn, subject, message));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Sns_publishes_to_configured_topic()
    {
        var sns = new FakeSns();
        var provider = new SnsProvider(_settings, sns);
        Assert.False(await provider.IsConfiguredAsync(default));

        await _settings.SetAsync(NotificationSettingKeys.SnsTopicArn, "arn:aws:sns:eu-west-1:123456789012:alerts");
        Assert.True(await provider.IsConfiguredAsync(default));
        await provider.SendAsync(AlertMessage.JobFailed("R", "e"), default);

        Assert.Equal("arn:aws:sns:eu-west-1:123456789012:alerts", sns.Published[0].Topic);
        Assert.Contains("R", sns.Published[0].Message);
    }

    [Fact]
    public void Sns_subject_is_ascii_single_line_and_at_most_100_chars()
    {
        var subject = AwsSnsPublisher.SanitizeSubject("Backup failed\nüñí " + new string('x', 200));
        Assert.True(subject.Length <= 100);
        Assert.DoesNotContain('\n', subject);
        Assert.All(subject, c => Assert.InRange(c, ' ', '~'));
    }
}
