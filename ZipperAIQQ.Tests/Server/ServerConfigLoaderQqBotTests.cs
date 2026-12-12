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
///   都要认；认不出的值一律回落 <c>napcat</c>（回切路径必须始终存在）。</item>
/// </list>
/// <para>
/// ⚠️ 测试会写临时 YAML 再调 <see cref="ServerConfigLoader.Load"/>；它内部会先取环境变量再被 YAML 覆盖，
/// 所以每个用例都在 YAML 里把**必需项**写全（<c>llm.*</c> 与 <c>napcat.wsUrl</c>），不依赖这台机器的环境。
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
    public void QqBot_section_is_read_from_yaml_and_driver_is_normalized()
    {
        File.WriteAllText(_path, """

            napcat:
              wsUrl: ws://127.0.0.1:3001
            qq:
              driver: NAPCAT
            qqbot:
              appId: '1000000001'
              apiBase: https://example.test
              wsUrl: wss://example.test/websocket/
              intents: 33554432
              connectTimeoutSeconds: 7
              apiTimeoutSeconds: 9
              tokenRefreshLeadSeconds: 30
            """ + RequiredTail);

        var options = ServerConfigLoader.Load(_path);

        Assert.Equal("napcat", options.QqDriver);
        Assert.False(options.UseOfficialQq);
        Assert.Equal("1000000001", options.QqBot.AppId);
        Assert.Equal("https://example.test", options.QqBot.ApiBase);
        Assert.Equal("wss://example.test/websocket/", options.QqBot.WebSocketUrl);
        Assert.Equal(33554432, options.QqBot.Intents);
        Assert.Equal(7, options.QqBot.ConnectTimeoutSeconds);
        Assert.Equal(9, options.QqBot.ApiTimeoutSeconds);
        Assert.Equal(30, options.QqBot.TokenRefreshLeadSeconds);
    }

    [Fact]
    public void Unknown_driver_falls_back_to_napcat()
    {
        File.WriteAllText(_path, """

            napcat:
              wsUrl: ws://127.0.0.1:3001
            qq:
              driver: something-else
            """ + RequiredTail);

        var options = ServerConfigLoader.Load(_path);

        Assert.Equal("napcat", options.QqDriver);
    }

    [Fact]
    public void AppSecret_in_yaml_is_ignored_and_startup_still_refuses()
    {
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
