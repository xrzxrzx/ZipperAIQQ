using System.Text.Json;
using Microsoft.Data.Sqlite;
using Serilog;
using ZipperAIQQ.Channel.Filtering;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Agent.Comments;
using ZipperAIQQ.Server.Api;
using ZipperAIQQ.Server.Api.Handlers;
using ZipperAIQQ.Server.Channels;
using ZipperAIQQ.Server.Config;
using ZipperAIQQ.Server.Configuration;
using ZipperAIQQ.Server.Douyin;
using ZipperAIQQ.Server.Dto;
using ZipperAIQQ.Server.Mail;
using ZipperAIQQ.Storage;
using ZipperAIQQ.Storage.Config;
using ZipperAIQQ.Storage.Database;
using ZipperAIQQ.Storage.Mails;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// 第三方平台接入（S3-F / 决策七）：<c>getPlatforms</c> 不泄密 + <c>saveDouyin</c> 的加解密与生效。
/// </summary>
/// <remarks>
/// 用临时文件 SQLite（<see cref="SqliteDatabase"/> 每次读写开新连接，内存库会随连接消失）。
/// 加密用假实现（<c>enc:</c> 前缀）—— 这里要证的是"库里不是明文"，不是 DataProtection 本身。
/// </remarks>
public sealed class PlatformActionsTests : IAsyncLifetime
{
    private const string TokenPlain = "sidecar-super-secret-token";

    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"zipper-f-{Guid.NewGuid():N}.db");
    private string _connectionString = string.Empty;
    private SqliteDatabase _db = null!;
    private SqliteRuntimeSettingsStore _settings = null!;
    private SqliteConfigStore _configs = null!;
    private FakeProtector _protector = null!;
    private FakeChannel _channel = null!;
    private DouyinChannel _douyin = null!;
    private DouyinOptionsService _douyinOptions = null!;
    private MailOptionsService _mailSwitch = null!;

    public async Task InitializeAsync()
    {
        _connectionString = $"Data Source={_dbPath}";
        await new DatabaseInitializer(_connectionString, Logger).InitializeAsync();

        _db = new SqliteDatabase(_connectionString, Logger);
        _settings = new SqliteRuntimeSettingsStore(_db);
        _configs = new SqliteConfigStore(_db);
        _protector = new FakeProtector();

        // ServerOptions 有 3 个 required 成员：测试里给占位值
        var bootstrap = new ServerOptions
        {
            LlmApiKey = "test-key",
            LlmBaseUrl = "http://127.0.0.1:0",
            LlmModel = "test-model",
            Douyin = new DouyinOptions { Enabled = true, Token = TokenPlain },
        };

        _douyinOptions = new DouyinOptionsService(_settings, bootstrap, _protector, Logger);
        await _douyinOptions.InitializeAsync();

        // 邮件总开关的运行时版本（S3-F 补）：启动值默认关，测试里按需打开
        _mailSwitch = new MailOptionsService(_settings, new MailOptions(), Logger);
        await _mailSwitch.InitializeAsync();

        _douyin = new DouyinChannel(
            _douyinOptions.Current.ToOptions(),
            new ChatFilter(new ChatFilterOptions(), DouyinChannel.PlatformName),
            Logger);
        _channel = new FakeChannel();
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        try
        {
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
            // 连接池可能还占着句柄
        }
    }

    [Fact]
    public async Task GetPlatforms_NeverExposesSecrets()
    {
        // 一条带凭据的邮件账号：响应里只能有 hasSecret
        await new SqliteMailRepository(_db).UpsertAccountAsync(new MailAccount
        {
            Id = "qq-1",
            Address = "bot@example.com",
            ImapHost = "imap.example.com",
            Username = "bot@example.com",
            SecretCipher = "cipher-must-not-leak",
        });

        var action = new GetPlatformsAction(
            _channel, _douyin, _douyinOptions, new SqliteMailRepository(_db), _mailSwitch, _settings);
        var json = ToJson(await action.HandleAsync(EmptyPayload(), CancellationToken.None));

        var text = json.GetRawText();
        Assert.DoesNotContain("cipher-must-not-leak", text, StringComparison.Ordinal);
        Assert.DoesNotContain(TokenPlain, text, StringComparison.Ordinal);

        var account = json.GetProperty("mail").GetProperty("accounts")[0];
        Assert.True(account.GetProperty("hasSecret").GetBoolean());

        var douyin = json.GetProperty("douyin");
        Assert.True(douyin.GetProperty("tokenConfigured").GetBoolean());
        Assert.Equal("/ws/channel", douyin.GetProperty("endpoint").GetString());

        // 平台总览：qq + douyin 都在
        var platforms = json.GetProperty("platforms").EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToList();
        Assert.Contains("qq", platforms);
        Assert.Contains("douyin", platforms);
    }

    [Fact]
    public async Task SaveDouyin_ResponseShape_MatchesClientDto()
    {
        // 契约回归（2026-10-28 事故）：客户端 DTO 曾把 saved 声明成 bool，
        // 而服务端返回计数 → 反序列化抛异常，界面报「服务端返回的不是契约 JSON」，配置存不上。
        // 这里把"响应里每个字段的类型"钉死，改契约时必须同时改这里。
        var action = new SaveDouyinAction(_douyinOptions, _douyin, _configs);

        var json = ToJson(await action.HandleAsync(
            Payload("""{ "enabled": false, "maxTextLength": 9000 }"""),
            CancellationToken.None));

        Assert.Equal(JsonValueKind.Number, json.GetProperty("saved").ValueKind);
        Assert.True(
            json.GetProperty("skipped").ValueKind is JsonValueKind.True or JsonValueKind.False,
            "skipped 必须是布尔");
        Assert.Equal(JsonValueKind.Array, json.GetProperty("changed").ValueKind);
        Assert.True(json.GetProperty("connected").ValueKind is JsonValueKind.True or JsonValueKind.False);

        // changed 里只放**字段名**，别把值拼进去（界面上会显示成「maxTextLength=9000」这种怪东西）
        var changed = json.GetProperty("changed").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains("enabled", changed);
        Assert.Contains("maxTextLength", changed);
        Assert.DoesNotContain(changed, x => x is not null && x.Contains('=', StringComparison.Ordinal));
    }

    [Fact]
    public async Task SaveDouyin_StoresCipherNotPlaintext()
    {
        var action = new SaveDouyinAction(_douyinOptions, _douyin, _configs);

        var result = await action.HandleAsync(Payload("""{ "token": "new-plain-token" }"""), CancellationToken.None);

        var json = ToJson(result);
        Assert.False(json.GetProperty("skipped").GetBoolean());
        Assert.DoesNotContain("new-plain-token", json.GetRawText(), StringComparison.Ordinal);

        var stored = await _settings.GetAsync(DouyinOptionsService.TokenCipherKey, CancellationToken.None);
        Assert.NotNull(stored);
        Assert.NotEqual("new-plain-token", stored);
        Assert.StartsWith("enc:", stored, StringComparison.Ordinal);

        // 立即生效：通道拿到的也是新值
        Assert.Equal("new-plain-token", _douyinOptions.Current.Token);
    }

    [Fact]
    public async Task SaveDouyin_EmptyToken_ClearsIt()
    {
        var action = new SaveDouyinAction(_douyinOptions, _douyin, _configs);

        await action.HandleAsync(Payload("""{ "token": "" }"""), CancellationToken.None);

        Assert.Null(_douyinOptions.Current.Token);
        var stored = await _settings.GetAsync(DouyinOptionsService.TokenCipherKey, CancellationToken.None);
        Assert.True(string.IsNullOrEmpty(stored));
    }

    [Fact]
    public async Task SaveDouyin_LegacyAllowedSessionsPayload_IsIgnoredNotRejected()
    {
        // 会话白名单已并入「人员与名单」（access.douyin.whitelist）。
        // 老客户端还会带 allowedSessions 字段 —— 必须**忽略且不报错**，否则旧客户端直接存不上。
        var action = new SaveDouyinAction(_douyinOptions, _douyin, _configs);

        var json = ToJson(await action.HandleAsync(
            Payload("""{ "allowedSessions": ["douyin:p*"], "maxTextLength": 9000 }"""),
            CancellationToken.None));

        Assert.False(json.GetProperty("skipped").GetBoolean());
        Assert.Contains("maxTextLength", json.GetProperty("changed").EnumerateArray().Select(x => x.GetString()));
        Assert.DoesNotContain(
            "allowedSessions",
            json.GetProperty("changed").EnumerateArray().Select(x => x.GetString()));

        // 也不再写老键
        var stored = await _settings.GetAsync(DouyinOptionsService.LegacyAllowedSessionsKey, CancellationToken.None);
        Assert.True(string.IsNullOrEmpty(stored));
    }

    [Fact]
    public async Task InitializeAsync_MigratesLegacyAllowedSessionsIntoWhitelist()
    {
        // 老的 douyin.allowedSessions 有值、名单还空 → 启动时搬到 access.douyin.whitelist，并清掉老键
        await _settings.SetAsync("douyin.allowedSessions", "douyin:p1,douyin:g2", CancellationToken.None);

        await _douyinOptions.InitializeAsync();

        var whitelist = await _settings.GetAsync(
            ZipperAIQQ.Server.Access.AccessKeys.Whitelist("douyin"), CancellationToken.None);
        Assert.Equal("douyin:p1,douyin:g2", whitelist);

        var legacy = await _settings.GetAsync(DouyinOptionsService.LegacyAllowedSessionsKey, CancellationToken.None);
        Assert.True(string.IsNullOrEmpty(legacy));
    }

    [Fact]
    public async Task SaveDouyin_UnchangedValues_ReturnSkippedInsteadOfBadRequest()
    {
        // 客户端把配置原样再存一次：不该报 400（与 setAccess 同口径）
        var action = new SaveDouyinAction(_douyinOptions, _douyin, _configs);

        var result = await action.HandleAsync(
            Payload("""{ "enabled": true, "sendTimeoutMs": 15000 }"""), CancellationToken.None);

        var json = ToJson(result);
        Assert.True(json.GetProperty("skipped").GetBoolean());
        Assert.Equal(0, json.GetProperty("saved").GetInt32());
    }

    [Fact]
    public async Task SaveDouyin_InvalidTimeout_ReturnsBadRequest()
    {
        var action = new SaveDouyinAction(_douyinOptions, _douyin, _configs);

        var ex = await Assert.ThrowsAsync<ApiException>(() =>
            action.HandleAsync(Payload("""{ "sendTimeoutMs": 0 }"""), CancellationToken.None));

        Assert.Equal(ApiResponse.BadRequest, ex.Code);
    }

    // ─────────────────────────── 邮件运行时开关（S3-F 补）───────────────────────────

    [Fact]
    public async Task SaveMail_PersistsAndReflectsInGetPlatforms()
    {
        Assert.False(_mailSwitch.Enabled); // 启动默认关

        var action = new SaveMailAction(_mailSwitch, _configs);
        var json = ToJson(await action.HandleAsync(Payload("""{ "enabled": true }"""), CancellationToken.None));

        Assert.True(json.GetProperty("enabled").GetBoolean());
        Assert.Equal(1, json.GetProperty("saved").GetInt32());

        // 落库 + 运行时生效
        var stored = await _settings.GetAsync(MailOptionsService.EnabledKey, CancellationToken.None);
        Assert.Equal("1", stored);
        Assert.True(_mailSwitch.Enabled);

        // getPlatforms 读的是运行时真值
        var get = new GetPlatformsAction(
            _channel, _douyin, _douyinOptions, new SqliteMailRepository(_db), _mailSwitch, _settings);
        var platforms = ToJson(await get.HandleAsync(EmptyPayload(), CancellationToken.None));
        Assert.True(platforms.GetProperty("mail").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task SaveMail_PersonaDigestToggle_PersistsAndExposesInGetPlatforms()
    {
        // 「汇总再经人格润色」是可选开关（2026-10-28 用户要求）
        Assert.True(_mailSwitch.PersonaDigest); // 默认开

        var action = new SaveMailAction(_mailSwitch, _configs);
        var json = ToJson(await action.HandleAsync(Payload("""{ "personaDigest": false }"""), CancellationToken.None));

        Assert.False(json.GetProperty("personaDigest").GetBoolean());
        Assert.False(json.GetProperty("enabled").GetBoolean()); // 没传就不动
        Assert.Equal(1, json.GetProperty("saved").GetInt32());

        var stored = await _settings.GetAsync(MailOptionsService.PersonaDigestKey, CancellationToken.None);
        Assert.Equal("0", stored);

        var get = new GetPlatformsAction(
            _channel, _douyin, _douyinOptions, new SqliteMailRepository(_db), _mailSwitch, _settings);
        var platforms = ToJson(await get.HandleAsync(EmptyPayload(), CancellationToken.None));
        Assert.False(platforms.GetProperty("mail").GetProperty("personaDigest").GetBoolean());
    }

    [Fact]
    public async Task SaveMail_BothTogglesInOneCall_ChangesBoth()
    {
        var action = new SaveMailAction(_mailSwitch, _configs);

        var json = ToJson(await action.HandleAsync(
            Payload("""{ "enabled": true, "personaDigest": false }"""), CancellationToken.None));

        Assert.True(json.GetProperty("enabled").GetBoolean());
        Assert.False(json.GetProperty("personaDigest").GetBoolean());
        Assert.Equal(2, json.GetProperty("saved").GetInt32());
    }

    [Fact]
    public async Task SaveMail_UnchangedValue_ReturnsSkipped()
    {
        var action = new SaveMailAction(_mailSwitch, _configs);

        var first = ToJson(await action.HandleAsync(Payload("""{ "enabled": true }"""), CancellationToken.None));
        Assert.False(first.GetProperty("skipped").GetBoolean());

        // 原样再存一次：不算错，也不重复审计
        var second = ToJson(await action.HandleAsync(Payload("""{ "enabled": true }"""), CancellationToken.None));
        Assert.True(second.GetProperty("skipped").GetBoolean());
        Assert.Equal(0, second.GetProperty("saved").GetInt32());
    }

    [Fact]
    public async Task SaveMail_InvalidPayload_ReturnsBadRequest()
    {
        var action = new SaveMailAction(_mailSwitch, _configs);

        var ex = await Assert.ThrowsAsync<ApiException>(() =>
            action.HandleAsync(Payload("""{ "enabled": "yes" }"""), CancellationToken.None));

        Assert.Equal(ApiResponse.BadRequest, ex.Code);
    }

    // ─────────────────────────── 辅助 ───────────────────────────

    // ─────────────────────────── 评论区回复（客户端可改）───────────────────────────

    [Fact]
    public async Task SaveDouyin_CommentSettings_PersistExposeAndReload()
    {
        var action = new SaveDouyinAction(_douyinOptions, _douyin, _configs);

        var json = ToJson(await action.HandleAsync(Payload("""
            {
              "commentWriteEnabled": true,
              "commentNoticeEnabled": true,
              "commentNoticeAutoReplyEnabled": true,
              "commentReplyPerDay": 30,
              "commentReplyIntervalSeconds": 15,
              "commentReplyOncePerTarget": false,
              "commentTimeoutSeconds": 240
            }
            """), CancellationToken.None));

        var changed = json.GetProperty("changed").EnumerateArray().Select(x => x.GetString()).ToList();
        Assert.Contains("commentWriteEnabled", changed);
        Assert.Contains("commentNoticeAutoReplyEnabled", changed);
        Assert.Contains("commentReplyPerDay", changed);

        // 内存快照立即生效（通道 / 评论服务读的都是它）
        var current = _douyinOptions.Current.Comment;
        Assert.True(current.WriteEnabled);
        Assert.True(current.NoticeEnabled);
        Assert.True(current.NoticeAutoReplyEnabled);
        Assert.Equal(30, current.ReplyPerDay);
        Assert.Equal(15, current.ReplyIntervalSeconds);
        Assert.False(current.ReplyOncePerTarget);
        Assert.Equal(240, current.TimeoutSeconds);
        Assert.Equal(30, _douyinOptions.Current.ToOptions().Comment.ReplyPerDay);
        Assert.Equal(240, _douyinOptions.Current.ToOptions().Comment.TimeoutSeconds);

        // getPlatforms 回传给客户端界面
        var get = new GetPlatformsAction(
            _channel, _douyin, _douyinOptions, new SqliteMailRepository(_db), _mailSwitch, _settings);
        var read = ToJson(await get.HandleAsync(EmptyPayload(), CancellationToken.None));
        var comment = read.GetProperty("douyin").GetProperty("comment");
        Assert.True(comment.GetProperty("writeEnabled").GetBoolean());
        Assert.Equal(30, comment.GetProperty("replyPerDay").GetInt32());
        Assert.False(comment.GetProperty("replyOncePerTarget").GetBoolean());
        Assert.Equal(240, comment.GetProperty("timeoutSeconds").GetInt32());

        // 重启后仍从库里读回（不能只活在内存快照里）
        var bootstrap = new ServerOptions
        {
            LlmApiKey = "test-key",
            LlmBaseUrl = "http://127.0.0.1:0",
            LlmModel = "test-model",
            Douyin = new DouyinOptions { Enabled = true, Token = TokenPlain },
        };
        var reloaded = new DouyinOptionsService(_settings, bootstrap, _protector, Logger);
        await reloaded.InitializeAsync();
        var after = reloaded.Current.Comment;
        Assert.True(after.NoticeAutoReplyEnabled);
        Assert.Equal(30, after.ReplyPerDay);
        Assert.Equal(15, after.ReplyIntervalSeconds);
        Assert.False(after.ReplyOncePerTarget);
        Assert.Equal(240, after.TimeoutSeconds);
    }

    [Fact]
    public async Task SaveDouyin_CommentReplyPerDay_OutOfRangeOrWrongType_IsBadRequest()
    {
        var action = new SaveDouyinAction(_douyinOptions, _douyin, _configs);

        foreach (var json in new[]
                 {
                     """{ "commentReplyPerDay": 0 }""",
                     """{ "commentReplyPerDay": 5000 }""",
                     """{ "commentReplyPerDay": "30" }""",
                     """{ "commentWriteEnabled": "yes" }""",
                     """{ "commentTimeoutSeconds": 4 }""",
                     """{ "commentTimeoutSeconds": 601 }""",
                     """{ "commentTimeoutSeconds": "120" }""",
                 })
        {
            var ex = await Assert.ThrowsAsync<ApiException>(() =>
                action.HandleAsync(Payload(json), CancellationToken.None));
            Assert.Equal(ApiResponse.BadRequest, ex.Code);
        }

        Assert.Equal(10, _douyinOptions.Current.Comment.ReplyPerDay); // 没被改
        Assert.Equal(180, _douyinOptions.Current.Comment.TimeoutSeconds); // 新默认 180
    }

    [Fact]
    public async Task DouyinCommentService_FollowsDynamicOptions_WithoutRestart()
    {
        // 同一个服务实例：写开关 / 日配额在保存后立刻按新值判（不再吃构造时的旧副本）
        var gate = new CapturingGate();
        var service = new DouyinCommentService(new ReadyCommentSource(), _douyinOptions, gate, Logger);

        Assert.False(service.CanReply); // 默认关

        await _douyinOptions.UpdateAsync(
            enabled: null, token: null, sendTimeoutMs: null, maxTextLength: null, queryTimeoutMs: null, driver: null,
            commentWriteEnabled: true,
            commentNoticeEnabled: true,
            commentNoticeAutoReplyEnabled: true,
            commentReplyPerDay: 30,
            ct: CancellationToken.None);

        Assert.True(service.CanReply);

        var outcome = await service.ReplyAsync(new CommentReplyRequest(
            ItemId: "7720592746888662299", Text: "test reply", CommentId: "c1"));

        Assert.True(outcome.Ok);
        Assert.NotNull(gate.LastQuota);
        Assert.Equal(30, gate.LastQuota!.PerDay); // 日配额确实放宽到 30
    }

    private static JsonElement EmptyPayload() => JsonDocument.Parse("{}").RootElement;

    private static JsonElement Payload(string json) => JsonDocument.Parse(json).RootElement;

    private static JsonElement ToJson(object? value) =>
        JsonSerializer.SerializeToElement(value);

    /// <summary>假加密：<c>enc:明文</c>。要证的是"库里不是明文"，不是 DataProtection 本身。</summary>
    private sealed class FakeProtector : ISecretProtector
    {
        public string Protect(string plaintext) => "enc:" + plaintext;

        public string? Unprotect(string? cipher) =>
            string.IsNullOrEmpty(cipher) ? null
            : cipher.StartsWith("enc:", StringComparison.Ordinal) ? cipher[4..]
            : null;
    }

    /// <summary>只读就绪的评论源：不碰网络，专门喂动态选项测试。</summary>
    private sealed class ReadyCommentSource : IDouyinCommentSource
    {
        public bool IsReady => true;

        public string NotReadyReason => string.Empty;

        public Task<DouyinCommentList> ListAsync(
            string itemId, int maxPages, int maxComments, int timeoutMs, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<DouyinCommentReplyResult> ReplyAsync(
            DouyinCommentReplyRequest request, int timeoutMs, CancellationToken ct = default) =>
            Task.FromResult(new DouyinCommentReplyResult(
                request.ItemId, DryRun: !request.Commit, MatchedBy: "id", Readback: true, Note: null));
    }

    /// <summary>记下最后一次 CheckAsync 的配额，用来断言动态选项真的传到了闸门。</summary>
    private sealed class CapturingGate : IWriteGate
    {
        public WriteQuota? LastQuota { get; private set; }

        public Task<WriteDecision> CheckAsync(
            WriteQuota quota, string targetKey, DateTimeOffset now, CancellationToken ct = default)
        {
            LastQuota = quota;
            return Task.FromResult(WriteDecision.Allow());
        }

        public Task RecordAsync(
            WriteQuota quota, string targetKey, string? itemId, string? commentId,
            bool ok, string? note, DateTimeOffset now, CancellationToken ct = default) =>
            Task.CompletedTask;

        public Task<bool> TryReserveAsync(
            WriteQuota quota, string targetKey, string? itemId, string? commentId,
            DateTimeOffset now, CancellationToken ct = default) =>
            Task.FromResult(true);

        public Task<bool> TryReleaseAsync(
            WriteQuota quota, string targetKey, string? itemId, string? commentId,
            string note, DateTimeOffset now, CancellationToken ct = default) =>
            Task.FromResult(true);
    }

    /// <summary>假通道：两个平台，各自有自己的 selfId。</summary>
    private sealed class FakeChannel : IMessageChannel
    {
        private readonly System.Threading.Channels.Channel<InboundEvent> _inbound =
            System.Threading.Channels.Channel.CreateUnbounded<InboundEvent>();

        public string Platform => "qq";

        public IReadOnlyList<string> Platforms => ["qq", "douyin"];

        public string? SelfId => "10001";

        public string? SelfIdFor(string platform) => platform switch
        {
            "qq" => "10001",
            "douyin" => null,
            _ => null,
        };

        public ChannelCapabilities Capabilities => ChannelCapabilities.Standard;

        public Task StartAsync(CancellationToken ct = default) => Task.CompletedTask;

        public async IAsyncEnumerable<InboundEvent> ReceiveAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            await foreach (var evt in _inbound.Reader.ReadAllAsync(ct))
            {
                yield return evt;
            }
        }

        public Task SendAsync(OutgoingMessage message, CancellationToken ct) => Task.CompletedTask;
    }
}
