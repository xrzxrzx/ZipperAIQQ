using System.Net.WebSockets;
using System.Text.Json.Nodes;
using Serilog;
using ZipperAIQQ.Channel.Filtering;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.NapCat;
using ZipperAIQQ.Transport;
using ZipperAIQQ.Transport.Client;

namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// NapCat（OneBot 11）出站：**没有 markdown 能力时的降级**。
/// </summary>
/// <remarks>
/// <para>
/// OneBot 11 协议里没有 markdown 段（<c>ChannelCapabilities.Markdown</c> 只在官方通道上是 true），
/// 所以 <see cref="MarkdownSegment"/> 到这边必须变成 <c>type=text</c> 原样发出去：
/// 星号会字面显示，但**内容一个字都不能丢，更不许抛异常**。
/// </para>
/// <para>
/// 用假传输层 + 自动回 <c>echo</c> 的方式跑完 <see cref="NapCatChannel.SendAsync"/> 的真实路径
/// ——不复制一份拼装逻辑进测试，也不发任何网络请求。
/// </para>
/// </remarks>
public sealed class NapCatChannelOutboundTests
{
    private static readonly ILogger Logger = new LoggerConfiguration().CreateLogger();

    private static NapCatOptions Options => new()
    {
        WebSocketUrl = "ws://127.0.0.1:17011",
        ApiTimeoutSeconds = 5,
    };

    private static ChatRef PrivateChat() =>
        new() { Platform = "qq", Type = ChatType.Private, Id = "10001" };

    [Fact]
    public async Task markdown段降级成纯文本发出且不抛()
    {
        var transport = new EchoingTransport();
        var channel = CreateChannel(transport);
        await channel.StartAsync();

        await channel.SendAsync(
            new OutgoingMessage
            {
                Chat = PrivateChat(),
                Segments = [new MarkdownSegment("**状态**\n- 模型：`deepseek-chat`")],
            },
            CancellationToken.None);

        var frame = Assert.Single(transport.Sent);
        Assert.Equal("send_private_msg", (string)frame["action"]!);

        var message = frame["params"]!["message"]!.AsArray();
        var element = Assert.Single(message);

        Assert.Equal("text", (string)element!["type"]!);
        Assert.Equal("**状态**\n- 模型：`deepseek-chat`", (string)element["data"]!["text"]!);
    }

    [Fact]
    public async Task markdown段与文本段混排时各自成段且保持顺序()
    {
        var transport = new EchoingTransport();
        var channel = CreateChannel(transport);
        await channel.StartAsync();

        await channel.SendAsync(
            new OutgoingMessage
            {
                Chat = PrivateChat(),
                Segments =
                [
                    new TextSegment("开头 "),
                    new MarkdownSegment("**加粗**"),
                    new TextSegment(" 结尾"),
                ],
            },
            CancellationToken.None);

        var message = Assert.Single(transport.Sent)["params"]!["message"]!.AsArray();

        Assert.Equal(3, message.Count);
        Assert.Equal("开头 ", (string)message[0]!["data"]!["text"]!);
        Assert.Equal("**加粗**", (string)message[1]!["data"]!["text"]!);
        Assert.Equal(" 结尾", (string)message[2]!["data"]!["text"]!);
    }

    private static NapCatChannel CreateChannel(IClientTransport transport) =>
        new(
            transport,
            new ChatFilter(new ChatFilterOptions(), "qq"),
            Options,
            Logger);

    /// <summary>假传输层：记下出站帧，并立刻按 <c>echo</c> 回一个 <c>status=ok</c>。</summary>
    private sealed class EchoingTransport : IClientTransport
    {
        public Func<JsonNode, ValueTask>? EventHandler { get; set; }

        public List<JsonObject> Sent { get; } = [];

        public bool IsConnected => false;

        public Task Completion => Task.CompletedTask;

        public event Action<WebSocketTransportState>? StateChanged
        {
            add { }
            remove { }
        }

        public Task ConnectAsync(Uri uri, string? accessToken = null, CancellationToken ct = default) =>
            Task.CompletedTask;

        public void Attach(WebSocket socket)
        {
        }

        public async Task SendAsync(JsonNode message)
        {
            var payload = Assert.IsType<JsonObject>(message.DeepClone());
            Sent.Add(payload);

            // 通道在等 echo 对号入座；不回就只会撞到 ApiTimeoutSeconds
            if (EventHandler is { } handler && payload["echo"] is JsonValue echoValue
                && echoValue.TryGetValue<string>(out var echo))
            {
                await handler(new JsonObject
                {
                    ["status"] = "ok",
                    ["retcode"] = 0,
                    ["echo"] = echo,
                    ["data"] = new JsonObject { ["message_id"] = 1 },
                });
            }
        }

        public Task CloseAsync(WebSocketCloseStatus status) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
