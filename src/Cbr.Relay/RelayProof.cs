using System.Security.Cryptography;
using System.Text;
using Cbr.Security;

namespace Cbr.Relay;

/// <summary>
/// 中转用来核对设备密钥的两段文本。收发两端各有一份同样的实现（<see cref="Cbr.Protocol.RelayRegistration"/>），
/// 这里按协议原文自己拼，不依赖对方的辅助方法。
/// </summary>
public static class RelayProof
{
    public const string HostLabel = "cbr-relay/1 host\n";
    public const string KeyLoginLabel = "cbr-relay/1 key-login\n";

    /// <summary>计算机登记时签的东西：<c>SHA256("cbr-relay/1 host\n" ‖ nonce)</c>。</summary>
    public static byte[] HostHash(ReadOnlySpan<byte> nonce) =>
        SHA256.HashData([.. Encoding.ASCII.GetBytes(HostLabel), .. nonce]);

    /// <summary>用访问密钥登录时签的东西：<c>SHA256("cbr-relay/1 key-login\n" ‖ challenge)</c>。</summary>
    public static byte[] KeyLoginHash(ReadOnlySpan<byte> challenge) =>
        SHA256.HashData([.. Encoding.ASCII.GetBytes(KeyLoginLabel), .. challenge]);

    /// <summary>从 base64 读出 65 字节公钥；失败返回 null。</summary>
    public static DevicePublicKey? TryParsePublicKey(string? base64)
    {
        if (string.IsNullOrEmpty(base64) || base64.Length > 120) return null;
        try
        {
            var bytes = Convert.FromBase64String(base64);
            return bytes.Length == DevicePublicKey.Length ? DevicePublicKey.Parse(bytes) : null;
        }
        catch (Exception e) when (e is FormatException or CryptographicException)
        {
            return null;
        }
    }

    /// <summary>核对一段 64 字节的 base64 签名（r‖s）。</summary>
    public static bool VerifySignature(string? publicKey, string? signature, ReadOnlySpan<byte> hash)
    {
        if (TryParsePublicKey(publicKey) is not { } key || string.IsNullOrEmpty(signature)) return false;
        try
        {
            return key.Verify(hash, Convert.FromBase64String(signature));
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
