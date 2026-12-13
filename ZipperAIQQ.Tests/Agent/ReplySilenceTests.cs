using ZipperAIQQ.Agent.Reply;

namespace ZipperAIQQ.Tests.Agent;

/// <summary>
/// 沉默哨兵判据（BUG-10）：<c>SKIP</c> 是给程序的信号，判据必须**紧**——
/// 只认"整段就是哨兵"，正常句子一句都不能误吞。
/// </summary>
public sealed class ReplySilenceTests
{
    [Theory]
    [InlineData("SKIP")]
    [InlineData("skip")]
    [InlineData(" Skip ")]
    [InlineData("SKIP.")]
    [InlineData("skip。")]
    public void IsSilence_SentinelOnly_ReturnsTrue(string text)
    {
        Assert.True(ReplySilence.IsSilence(text), $"「{text}」应判为沉默哨兵");
    }

    [Theory]
    [InlineData("SKIP 一下吧")]          // 正常句子：以哨兵开头但后面还有话
    [InlineData("skip this")]            // 英文正常句子
    [InlineData("")]                     // 空串：不是哨兵（也不算沉默，只是没内容）
    [InlineData("   ")]                  // 纯空白
    [InlineData(null)]
    [InlineData("SKIPSKIPSKIPSKIP")]     // 超过 8 字符上限
    public void IsSilence_NotSentinel_ReturnsFalse(string? text)
    {
        Assert.False(ReplySilence.IsSilence(text), $"「{text}」不该判为沉默哨兵");
    }

    [Fact]
    public void Sentinel_IsTheWordTheSchedulerPromptTeaches()
    {
        // 提示词里教的是 SKIP —— 两处口径不能各自漂走
        Assert.Equal("SKIP", ReplySilence.Sentinel);
    }
}
