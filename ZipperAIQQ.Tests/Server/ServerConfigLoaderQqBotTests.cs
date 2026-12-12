using ZipperAIQQ.Server.Configuration;

namespace ZipperAIQQ.Tests.Server;

/// <summary>
/// <c>config/server.yaml</c> 里 <c>qq</c> / <c>qqbot</c> 两节的加载口径（B1 收尾）。
/// </summary>
/// <remarks>
/// <para>
/// 这里锁两条**纪律**，而不只是"能读到值"：
/// </para>
/// <list type="number">
///   <item><b>appSecret 不走 YAML</b>：server.yaml 会被部署脚本备份、也可能被误提交，
///   明文密钥落盘就收不回来。所以即使 YAML 里写了 <c>qqbot.appSecret</c>，也**不能**被采纳
///   —— 校验必须照样因为它缺失而拒绝启动。</item>
///   <item><b>驱动值大小写不敏感并回落</b>：<c>qq.driver</c> 写 <c>NAPCAT</c> / <c>Official</c>
///   都要认；认不出的值一律回落 <c>official</c>（B6 之后的唯一可用值）。</item>
///   <item><b>已归档的驱动值照旧被识别</b>：<c>napcat</c> 不会被悄悄改写 ——
///   它读进来是 <c>napcat</c>，然后由启动校验明确拒绝（<c>ServerOptions.ValidateRequired</c>）。</item>
/// </list>
/// <para>
/// ⚠️ 测试会写临时 YAML 再调 <see cref="ServerConfigLoader.Load"/>；它内部会先取环境变量再被 YAML 覆盖。
/// B6 之后必需项是 <c>llm.*</c> 与 <c>qqbot.appId</c>（<c>napcat.wsUrl</c> 已不再是必需项），
/// 而 <c>appSecret</c> 只能走环境变量 —— 需要"加载成功"的用例统一借 <see cref="QqBotTestEnv.WithAppSecret"/>，
/// 不依赖这台机器的真实环境。
/// </para>
/// </remarks>
public sealed class ServerConfigLoaderQqBotTests : IDisposable
{
    private readonly string _path =
        Path.Combine(Path.GetTempPath(), $"zipper-qqbot-{Guid.NewGuid():N}.yaml");

    public void Dispose()
    {
        try
        {
            if (File.Exists(_path))
            {
                File.Delete(_path);
            }
        }
        catch (IOException)
        {
            // 临时文件删不掉不影响测试结论
        }
    }

    private const string RequiredTail = """

        llm:
          apiKey: test-key
          baseUrl: http://127.0.0.1:1
          model: test-model
        """;

    [Fact]
    public void QqBot_section_is_read_from_yaml()
    {
        File.WriteAllText(_path, """

            napcat:
              wsUrl: ws://127.0.0.1:3001
            qq:
              driver: Official
            qqbot:
              appId: '1000000001'
              apiBase: https://example.test
              wsUrl: wss://example.test/websocket/
              intents: 33554432
              connectTimeoutSeconds: 7
              apiTimeoutSeconds: 9
              tokenRefreshLeadSeconds: 30
            """ + RequiredTail);

        using var secret = QqBotTestEnv.WithAppSecret();
        var options = ServerConfigLoader.Load(_path);

        // legacy 的 napcat.wsUrl 照旧读进来（字段保留兼容旧 yaml），但**不再参与校验**
        Assert.Equal("ws://127.0.0.1:3001", options.NapCatWebSocketUrl);

        // 大小写不敏感
        Assert.Equal("official", options.QqDriver);
        Assert.True(options.UseOfficialQq);

        Assert.Equal("1000000001", options.QqBot.AppId);
        Assert.Equal("https://example.test", options.QqBot.ApiBase);
        Assert.Equal("wss://example.test/websocket/", options.QqBot.WebSocketUrl);
        Assert.Equal(33554432, options.QqBot.Intents);
        Assert.Equal(7, options.QqBot.ConnectTimeoutSeconds);
        Assert.Equal(9, options.QqBot.ApiTimeoutSeconds);
        Assert.Equal(30, options.QqBot.TokenRefreshLeadSeconds);
    }

    [Fact]
    public void Retired_napcat_driver_refuses_to_start_from_yaml()
    {
        // B6 的 fail-fast 走的是**真实启动路径**：yaml 里还写着 napcat 的旧部署，
        // 一加载就得到"已归档 + 归档点 + 看哪份文档"，而不是被静默换一条链路。
        File.WriteAllText(_path, """

            napcat:
              wsUrl: ws://127.0.0.1:3001
            qq:
              driver: NAPCAT
            qqbot:
              appId: '1000000001'
            """ + RequiredTail);

        using var secret = QqBotTestEnv.WithAppSecret();
        var ex = Assert.Throws<InvalidOperationException>(() => ServerConfigLoader.Load(_path));

        Assert.Contains("archive/napcat-onebot-2026-12", ex.Message);
        Assert.Contains("NapCat-OneBot通道归档.md", ex.Message);
    }

    [Fact]
    public void Unknown_driver_falls_back_to_official()
    {
        File.WriteAllText(_path, """

            napcat:
              wsUrl: ws://127.0.0.1:3001
            qq:
              driver: something-else
            qqbot:
              appId: '1000000001'
            """ + RequiredTail);

        using var secret = QqBotTestEnv.WithAppSecret();
        var options = ServerConfigLoader.Load(_path);

        Assert.Equal("official", options.QqDriver);
        Assert.True(options.UseOfficialQq);
    }

    [Fact]
    public void AppSecret_in_yaml_is_ignored_and_startup_still_refuses()
    {
        // 这条用例的前提是"环境里没有 ZIPPER_QQBOT_SECRET" —— 拿锁把它变成真的前提：
        // 别的测试类正在临时塞 secret 时，不拿锁就会偶发"加载成功"再变红（2026-12-12 实测到）。
        using var noSecret = QqBotTestEnv.WithNoAppSecret();

        // 关键用例：YAML 里明明写了 secret，也必须当它不存在 —— 因为它只该来自环境变量。
        File.WriteAllText(_path, """

            qq:
              driver: official
            qqbot:
              appId: '1000000001'
              appSecret: 'must-not-be-accepted-from-yaml'
            """ + RequiredTail);

        var ex = Assert.Throws<InvalidOperationException>(() => ServerConfigLoader.Load(_path));

        Assert.Contains("ZIPPER_QQBOT", ex.Message);
    }
}
