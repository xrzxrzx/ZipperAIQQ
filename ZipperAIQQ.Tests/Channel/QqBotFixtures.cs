namespace ZipperAIQQ.Tests.Channel;

/// <summary>
/// QQ 官方网关的**真实报文**夹具（来源 <c>tmp/qqbot-probe/out/ws-frames.jsonl</c>，2026-12-11/12 探针）。
/// </summary>
/// <remarks>
/// <para>
/// 为什么不手搓：这些帧的字段形状（<c>message_scene.ext</c> 的 <c>msg_idx</c>、图片/语音的
/// <c>content</c> 为空串、<c>author.bot</c>）都是**实测**出来的，手搓的假帧会把 bug 一起复制进来。
/// </para>
/// <para>
/// 少数没在探针里出现的类型（入退群 / 好友 / 进群申请）明确标注为"构造"，结构照官方文档 + 实测同构字段写。
/// </para>
/// </remarks>
internal static class QqBotFixtures
{
    /// <summary>op=10 Hello（实测心跳间隔 41250 ms）</summary>
    public const string Hello = """{"op":10,"s":null,"t":null,"d":{"heartbeat_interval":41250}}""";

    /// <summary>op=11 心跳 ACK（免费的存活探针）</summary>
    public const string HeartbeatAck = """{"op":11,"s":null,"t":null,"d":null}""";

    /// <summary>READY：<c>user.id</c> 是机器人**全局**账号</summary>
    public const string Ready = """{"op":0,"s":1,"t":"READY","d":{"version":1,"session_id":"26bf041d-cfe7-4e47-92c8-548bcc5a34f9","user":{"id":"13270564693048573774","username":"小爱衣","bot":true,"status":1},"shard":[0,1]}}""";

    /// <summary>C2C_MESSAGE_CREATE：单聊文本（无 group_openid）</summary>
    public const string C2c = """{"op":0,"s":2,"t":"C2C_MESSAGE_CREATE","d":{"author":{"avatar":"https://thirdqq.qlogo.cn/bqqthird?key=z5LibEzWfiabnFllXr453AgohrGlicO54ARUhm7rjLt7sL7L8UgxPicvK6DZr3aDYCA0&kti=axrl6wAAAAA&s=640","bot":false,"id":"5B07FB870B26AEB0BFF67D5B894AFAFE","union_openid":"","user_openid":"5B07FB870B26AEB0BFF67D5B894AFAFE","username":"拉链"},"content":"测试","id":"ROBOT1.0_MDlCHbADngdtw9fb4Twd0HoVe9zlekojyccJIOFsQe3XMVoy.tGWwOMDBs2ajVlZ1DCa.6pBaDxDUGZ7Pp7lOr3ngGb.Wl-sLP-ZQpRmBmM!","message_scene":{"ext":["msg_idx=REFIDX_GoY1WBPRrL7Ztwi6o5OhLw9nm0XGxeg/CgS0K3TOQbsL7VWcJXSTtUO/9uUPTlpHAPcmJp7adml4+1FlSg3NMB8w1P1ranW0cUaSc4THeOgLgWykfSkqwPc6qez+fowA"],"source":"default"},"message_type":0,"timestamp":"2026-12-11T01:48:27+08:00"}}""";

    /// <summary>GROUP_MESSAGE_CREATE：群内非 @ 文本（群主开了全量接收）</summary>
    public const string GroupText = """{"op":0,"s":2,"t":"GROUP_MESSAGE_CREATE","d":{"author":{"avatar":"https://thirdqq.qlogo.cn/bqqthird?key=Iibb4Xof30zBlyalqgoIkwvMrRnPYBtUCEEEkF3U8HeeBCSib8iaYt4hPGUiczicBibjQx&kti=ax0wywAAAAA&s=640","bot":false,"id":"5B07FB870B26AEB0BFF67D5B894AFAFE","member_nickname":"拉链","member_openid":"5B07FB870B26AEB0BFF67D5B894AFAFE","member_role":"owner","union_openid":"","username":"拉链"},"content":"测试","group_id":"5EBB48FD3EEE82FF41D10572BAA5258A","group_openid":"5EBB48FD3EEE82FF41D10572BAA5258A","id":"ROBOT1.0_NCRv1nqilHuJt6l7wdqZNsjCs0GrKN0Xw0ZOsf2mYPMS15NHk1V5IVEXUm7WDFRiN5pgvXzfEGLjV8Z3EViRHFSIXc9DtkhyqOpC7Peg81E!","message_scene":{"ext":["msg_idx=REFIDX_cBVmqQuw5I6SlUAzRAAwLsCFqj2cNHt+mAmp3/RGpIQZL79y+m1M7L7WBeFI96aBgXE+Tf3xINPCYfEISF4ub0o98LDONEdshIY8HwLN2FYHiA15NHa9JUUmlIlIlE2c","auth_token=rauBPaSC5m1EemDDykSsO4ZR03M-BTgKOhHYmImtuQgsO6xuey9-mGmlwHbKaEI-Vd3WGZ1_HMBIva1FmMcdG6Ey089tgCt9ZpzttyX4kBNywRRCAj5UJtllSQ"],"source":"default"},"message_type":0,"timestamp":"2026-12-12T19:32:27+08:00"}}""";

    /// <summary>GROUP_MESSAGE_CREATE：群内图片 —— ⚠️ <c>content</c> 是空串，媒体全在 attachments</summary>
    public const string GroupImage = """{"op":0,"s":3,"t":"GROUP_MESSAGE_CREATE","d":{"attachments":[{"content":"","content_type":"image/jpeg","filename":"92C493E1777EF13041306DB7FE5B441F.jpg","height":1920,"size":105581,"url":"https://multimedia.nt.qq.com.cn/download?appid=1407&fileid=EhQmtDKuocIZXxbYxh1PkkAvy_m-oRjtuAYg_woo4PXhsePNmAMyBHByb2RQgL2jAVoQX_MR8LgqeLwuZCBEtDznQHoCa2OCAQJneg&rkey=CAISONPsN0nSR8aL4-GwFesrA80aJESOz8xgRS0pdu-z4x6Au8njHfmrg1e-5OlZ0Ipg5_ug7dFwFQg6&spec=0","width":892}],"author":{"avatar":"https://thirdqq.qlogo.cn/bqqthird?key=et4rokJr2Eem6lM8s7RQdyeqFiaPtZemNIJkBQQYU6iaBepHyhLhdcFGEF9S4RMibd2&kti=ax0xnAAAAAE&s=640","bot":false,"id":"5B07FB870B26AEB0BFF67D5B894AFAFE","member_nickname":"拉链","member_openid":"5B07FB870B26AEB0BFF67D5B894AFAFE","member_role":"owner","union_openid":"","username":"拉链"},"content":"","group_id":"5EBB48FD3EEE82FF41D10572BAA5258A","group_openid":"5EBB48FD3EEE82FF41D10572BAA5258A","id":"ROBOT1.0_NCRv1nqilHuJt6l7wdqZNrwg2ilASo7myBsUS4i1gYFqbUvgnjTL1vrfFsgttkMWgTFh7-ZYM0Gz3qtE.7NQiVSIXc9DtkhyqOpC7Peg81E!","message_scene":{"ext":["msg_idx=REFIDX_2yNX0ExH3Mfmy80o+2RwocCFqj2cNHt+mAmp3/RGpIQZL79y+m1M7L7WBeFI96aBgXE+Tf3xINPCYfEISF4ub0o98LDONEdshIY8HwLN2FYHiA15NHa9JUUmlIlIlE2c","auth_token=h8MqYNrkP8cHesnM8xC79ek41X7edTC_HMVJYKzFrYOTJJ9JSfa2CVbzhrPJy28BJNNSIKHNl4TPhJ-IukvxNTwn5ZXsBcTKArlAkliZTsz3piUMYxVB7GKuOA"],"source":"default"},"message_type":0,"timestamp":"2026-12-12T19:35:56+08:00"}}""";

    /// <summary>GROUP_MESSAGE_CREATE：群内语音 —— 直给 <c>asr_refer_text</c> + <c>voice_wav_url</c></summary>
    public const string GroupVoice = """{"op":0,"s":4,"t":"GROUP_MESSAGE_CREATE","d":{"attachments":[{"asr_refer_text":"你好你好你好你好。","content_type":"voice","filename":"43854095951bc2ccf6e7a4e97b350826.amr","size":4085,"url":"https://multimedia.nt.qq.com.cn/download?appid=1403&fileid=EhR_GxsIjYerglB7eUAXM8_yt048Txj1HyD7CiiI6rSz482YAzIEcHJvZFCA9SRaEDjgZk0WpzVvTv1kb1MjK1F6AmHXggECZ3o&rkey=CAMSqAHGtzhaJAf05fGqE0TkPEEPu20qiT1wCogOFt_qpNO-b8wN8nEFZUBA82GY0HgirLtpfSa7yGUv_uv4Ib7NPX0wpsqU10oFjGgqnCt6QuucjRjaD7uKGwLGdjg-VBw5us9PeGAs1uSK1WiixRKCfMVR9HeF0zTFs0X1VqFI7eQ0q7VkrtSb87gSRiFGGdLB2aaz3El0Utwm5m0GfikF-syfajRD80a-4tI","voice_wav_url":"https://qqbot.ugcimg.cn/uservoice/20261212193559_ddc3f154fbfc40d9b70ce18a22ef2b22.wav"}],"author":{"avatar":"https://thirdqq.qlogo.cn/bqqthird?key=et4rokJr2Eem6lM8s7RQdyeqFiaPtZemNIJkBQQYU6iaBepHyhLhdcFGEF9S4RMibd2&kti=ax0xnAAAAAE&s=640","bot":false,"id":"5B07FB870B26AEB0BFF67D5B894AFAFE","member_nickname":"拉链","member_openid":"5B07FB870B26AEB0BFF67D5B894AFAFE","member_role":"owner","union_openid":"","username":"拉链"},"content":"","group_id":"5EBB48FD3EEE82FF41D10572BAA5258A","group_openid":"5EBB48FD3EEE82FF41D10572BAA5258A","id":"ROBOT1.0_NCRv1nqilHuJt6l7wdqZNrBvxiUXbM-gv0DRfdGIk6BJW-q8Y-OJEeqQ-x1fQ235O6.BKTJWIeMYChNwheWI2VSIXc9DtkhyqOpC7Peg81E!","message_scene":{"ext":["msg_idx=REFIDX_UfsThF3IlpjySTcJJIjEScCFqj2cNHt+mAmp3/RGpIQZL79y+m1M7L7WBeFI96aBgXE+Tf3xINPCYfEISF4ub0o98LDONEdshIY8HwLN2FYHiA15NHa9JUUmlIlIlE2c","auth_token=DBGicS4RID53iFLAcOxM2efeRzuAhgvCCInbwcYw997ZeYVQoMqgfS5kdjN84oFA5e7NY1l7LnUbf2JXIfBI2kvgRv2drtXxB1y6OfkEX58B7wcelZcjaXHmzA"],"source":"default"},"message_type":0,"timestamp":"2026-12-12T19:35:59+08:00"}}""";

    /// <summary>群内 @ 机器人：与 <see cref="GroupText"/> 同构，只有 <c>t</c> 不同（探针没抓到过 @ 帧）。</summary>
    public static string GroupAt => GroupText.Replace(
        "\"t\":\"GROUP_MESSAGE_CREATE\"",
        "\"t\":\"GROUP_AT_MESSAGE_CREATE\"",
        StringComparison.Ordinal);

    // ── 以下为**构造**帧：探针期间没触发这些事件，结构照官方文档 + 实测同构字段写 ──

    /// <summary>构造：有人进群（GROUP_MEMBER_ADD）。</summary>
    public const string GroupMemberAdd = """{"op":0,"s":9,"t":"GROUP_MEMBER_ADD","d":{"group_openid":"5EBB48FD3EEE82FF41D10572BAA5258A","op_member_openid":"5B07FB870B26AEB0BFF67D5B894AFAFE","timestamp":"2026-12-12T20:01:00+08:00"}}""";

    /// <summary>构造：有人退群（GROUP_MEMBER_REMOVE）。</summary>
    public const string GroupMemberRemove = """{"op":0,"s":10,"t":"GROUP_MEMBER_REMOVE","d":{"group_openid":"5EBB48FD3EEE82FF41D10572BAA5258A","op_member_openid":"5B07FB870B26AEB0BFF67D5B894AFAFE","timestamp":"2026-12-12T20:02:00+08:00"}}""";

    /// <summary>构造：加好友（FRIEND_ADD）。</summary>
    public const string FriendAdd = """{"op":0,"s":11,"t":"FRIEND_ADD","d":{"openid":"5B07FB870B26AEB0BFF67D5B894AFAFE","timestamp":"2026-12-12T20:03:00+08:00"}}""";

    /// <summary>构造：机器人被加入群（GROUP_ADD_ROBOT）—— 既有 <c>NoticeType</c> 没有该语义位。</summary>
    public const string GroupAddRobot = """{"op":0,"s":12,"t":"GROUP_ADD_ROBOT","d":{"group_openid":"5EBB48FD3EEE82FF41D10572BAA5258A","op_member_openid":"5B07FB870B26AEB0BFF67D5B894AFAFE","timestamp":"2026-12-12T20:04:00+08:00"}}""";

    /// <summary>构造：非法 intents 的网关帧（op=9，实测配全订阅时会收到它 + close 4014）。</summary>
    public const string InvalidSession = """{"op":9,"s":null,"t":null,"d":false}""";

    /// <summary>机器人在该群的真实身份（来自 <c>bot_state.member_openid</c>，实测值）。</summary>
    public const string SelfMemberOpenId = "3F739E1F2C733620681C1483CFBC9B04";

    /// <summary>机器人全局账号（来自 READY <c>user.id</c>，实测值）。</summary>
    public const string SelfUserId = "13270564693048573774";

    /// <summary>入站群消息的 <c>msg_idx</c>（<c>REFIDX_…</c>，引用锚点）。</summary>
    public const string GroupMessageRefIdx =
        "REFIDX_cBVmqQuw5I6SlUAzRAAwLsCFqj2cNHt+mAmp3/RGpIQZL79y+m1M7L7WBeFI96aBgXE+Tf3xINPCYfEISF4ub0o98LDONEdshIY8HwLN2FYHiA15NHa9JUUmlIlIlE2c";

    /// <summary>入站群消息的 <c>id</c>（= 被动回复用的 <c>msg_id</c>）。</summary>
    public const string GroupMessageId =
        "ROBOT1.0_NCRv1nqilHuJt6l7wdqZNsjCs0GrKN0Xw0ZOsf2mYPMS15NHk1V5IVEXUm7WDFRiN5pgvXzfEGLjV8Z3EViRHFSIXc9DtkhyqOpC7Peg81E!";

    /// <summary>群 openid（实测 <c>group_id == group_openid</c>）。</summary>
    public const string GroupOpenId = "5EBB48FD3EEE82FF41D10572BAA5258A";
}
