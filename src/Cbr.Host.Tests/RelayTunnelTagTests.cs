using Cbr.Protocol;
using Cbr.Relay;
using Xunit;

namespace Cbr.Host.Tests;

/// <summary>
/// 一台计算机上的几条隧道共用一条登记连接：中转靠每帧开头的 4 字节隧道号把它们分开。
/// 这里只验分帧本身——号对了、内容一个字节没动、别人的帧不会被顺手送给自己。
/// </summary>
public sealed class RelayTunnelTagTests
{
    [Fact]
    public void FramesGoToTheTunnelNamedByTheirTag()
    {
        var session = new HostSession(null!, "nonce", "host-1");
        using var inboxA = new Inbox();
        using var inboxB = new Inbox();
        var a = Endpoint("tunnel-a");
        var b = Endpoint("tunnel-b");
        session.Attach(a, session.ChannelOf("tunnel-a"));
        session.Attach(b, session.ChannelOf("tunnel-b"));
        a.Peer = inboxA.Endpoint;
        b.Peer = inboxB.Endpoint;

        var first = Frame(0x01, [1, 2, 3]);
        var second = Frame(0x03, [9, 8, 7, 6]);
        Assert.True(session.ForwardFromHost(FrameHeader.WithTunnelTag(first, session.ChannelOf("tunnel-a")), out var gotA));
        Assert.True(session.ForwardFromHost(FrameHeader.WithTunnelTag(second, session.ChannelOf("tunnel-b")), out var gotB));

        Assert.Same(a, gotA);
        Assert.Same(b, gotB);
        // 号只给中转自己看：设备收到的还是宿主发出的原样记录。
        Assert.Equal(first, inboxA.Single());
        Assert.Equal(second, inboxB.Single());
    }

    [Fact]
    public void TaggedFrameThatLooksLikeAPlainRecordStillReachesTheRightTunnel()
    {
        var session = new HostSession(null!, "nonce", "host-1");
        using var inbox = new Inbox();
        var endpoint = Endpoint("tunnel-" + Guid.NewGuid().ToString("N"));
        session.Attach(endpoint, session.ChannelOf(endpoint.Tunnel.Id));
        endpoint.Peer = inbox.Endpoint;

        // 记录本身是一串“看着就像带了号”的字节：切开后内容一个字节也不能少。
        var frame = Frame(0x02, [0x04, 0x00, 0x00, 0x00, 0xAA, 0xBB]);
        Assert.True(session.ForwardFromHost(FrameHeader.WithTunnelTag(frame, session.ChannelOf(endpoint.Tunnel.Id)), out var got));
        Assert.Same(endpoint, got);
        Assert.Equal(frame, inbox.Single());
    }

    [Fact]
    public void MessageTooShortToCarryATagIsDropped()
    {
        var session = new HostSession(null!, "nonce", "host-1");
        // 比“4 字节号 + 6 字节帧头”还短的：不是登记连接上的东西，直接丢，不能当成某条隧道的帧。
        Assert.True(session.ForwardFromHost([0x01, 0x00, 0x00, 0x00, 0x01], out var got));
        Assert.Null(got);
    }

    private static TunnelEndpoint Endpoint(string tunnelId) =>
        new(new RelayState.TunnelRecord
        {
            Id = tunnelId,
            Host = new RelayState.DeviceRecord { Id = "host-" + tunnelId, Name = "宿主", Kind = "desktop" },
            Device = new RelayState.DeviceRecord { Id = "device-" + tunnelId, Name = "接收端", Kind = "desktop" },
            DeviceAddress = "127.0.0.1",
        }, isHost: false);

    /// <summary>一条像样的密文记录：帧头按打包格式写好，后面跟任意字节。</summary>
    private static byte[] Frame(byte type, byte[] body) => new FrameHeader((FrameType)type, FrameFlags.None, 0).Wrap(body);

    /// <summary>隧道对端的替身：只收下排进来的消息，不真发出去。</summary>
    private sealed class Inbox : IDisposable
    {
        private readonly System.Threading.Channels.Channel<byte[]> _received = System.Threading.Channels.Channel.CreateUnbounded<byte[]>();

        public Inbox()
        {
            Endpoint = new TunnelEndpoint(new RelayState.TunnelRecord
            {
                Id = "peer-" + Guid.NewGuid().ToString("N"),
                Host = new RelayState.DeviceRecord { Id = "host-peer", Name = "宿主", Kind = "desktop" },
                Device = new RelayState.DeviceRecord { Id = "device-peer", Name = "接收端", Kind = "desktop" },
                DeviceAddress = "127.0.0.1",
            }, isHost: true);
            // 写循环不跑（Start 没调）：把“排队”这一步换成自己收下，看看中转要送的到底是什么。
            Endpoint.Enqueue = message => _received.Writer.TryWrite(message);
        }

        public TunnelEndpoint Endpoint { get; }

        /// <summary>排进来的唯一一条消息（多一条少一条都算错）。</summary>
        public byte[] Single()
        {
            Assert.True(_received.Reader.TryRead(out var only), "对端一条都没收到");
            Assert.False(_received.Reader.TryRead(out _), "对端多收了一条");
            return only;
        }

        public void Dispose() => Endpoint.Finish();
    }
}
