using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Identity;
using Kitopia.Feature.DeviceCommunication.Serialization;

namespace Kitopia.Feature.DeviceCommunication.Security;

public sealed record BluetoothTextMessagePacket
{
    public int Version { get; init; }
    public string SenderPublicKey { get; init; } = string.Empty;
    public string RecipientPublicKey { get; init; } = string.Empty;
    public Guid MessageId { get; init; }
    public Guid ReceiptFor { get; init; }
    public long SentAtUnixMilliseconds { get; init; }
    public byte[] WrappedKey { get; init; } = [];
    public byte[] Nonce { get; init; } = [];
    public byte[] Ciphertext { get; init; } = [];
    public byte[] Tag { get; init; } = [];
    public byte[] Signature { get; init; } = [];
}

public static class BluetoothTextMessageCodec
{
    private const int CurrentVersion = 1;
    public const int MaximumTextBytes = 32 * 1024;
    public const int MaximumPacketBytes = 64 * 1024;
    private const int AesKeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;
    private static readonly TimeSpan MaximumClockSkew = TimeSpan.FromMinutes(5);
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static byte[] Encrypt(string text, DeviceIdentity sender, string recipientPublicKey,
        Guid? messageId = null, Guid receiptFor = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentException.ThrowIfNullOrWhiteSpace(recipientPublicKey);

        var plaintext = StrictUtf8.GetBytes(text);
        if (plaintext.Length > MaximumTextBytes)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new InvalidOperationException("Bluetooth chat messages cannot exceed 32 KiB of UTF-8 text.");
        }

        var key = RandomNumberGenerator.GetBytes(AesKeyBytes);
        try
        {
            using var recipient = RSA.Create();
            recipient.ImportSubjectPublicKeyInfo(Convert.FromBase64String(recipientPublicKey), out _);
            var wrappedKey = recipient.Encrypt(key, RSAEncryptionPadding.OaepSHA256);
            var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
            var ciphertext = new byte[plaintext.Length];
            var tag = new byte[TagBytes];
            using (var aes = new AesGcm(key, TagBytes))
            {
                aes.Encrypt(nonce, plaintext, ciphertext, tag);
            }

            var packet = new BluetoothTextMessagePacket
            {
                Version = CurrentVersion,
                SenderPublicKey = sender.PublicKey,
                RecipientPublicKey = recipientPublicKey,
                MessageId = messageId ?? Guid.NewGuid(),
                ReceiptFor = receiptFor,
                SentAtUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                WrappedKey = wrappedKey,
                Nonce = nonce,
                Ciphertext = ciphertext,
                Tag = tag
            };
            if (!DeviceDiscoverySignature.TrySignData(BuildSignedPayload(packet), sender.PrivateKey, out var signature))
            {
                throw new InvalidOperationException("Failed to authenticate Bluetooth chat message.");
            }

            packet = packet with { Signature = signature };
            var serialized = JsonSerializer.SerializeToUtf8Bytes(packet, DeviceCommunicationJsonSerializerContext.Default.BluetoothTextMessagePacket);
            if (serialized.Length > MaximumPacketBytes)
            {
                throw new InvalidOperationException("Bluetooth chat message is too large to send.");
            }

            return serialized;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    public static bool TryGetSenderPublicKey(ReadOnlySpan<byte> serialized, out string senderPublicKey)
    {
        senderPublicKey = ReadPacket(serialized)?.SenderPublicKey ?? string.Empty;
        return senderPublicKey.Length != 0;
    }

    // The sender is only a discovery lookup key until TryDecrypt authenticates this packet.
    internal static BluetoothTextMessagePacket? ReadPacket(ReadOnlySpan<byte> serialized)
    {
        if (serialized.IsEmpty || serialized.Length > MaximumPacketBytes) return null;

        try
        {
            var packet = JsonSerializer.Deserialize(serialized, DeviceCommunicationJsonSerializerContext.Default.BluetoothTextMessagePacket);
            return packet is { Version: CurrentVersion } && !string.IsNullOrWhiteSpace(packet.SenderPublicKey)
                ? packet : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static bool TryDecrypt(
        ReadOnlySpan<byte> serialized,
        DeviceIdentity recipient,
        string expectedSenderPublicKey,
        out string text,
        out Guid messageId,
        out Guid receiptFor,
        DateTimeOffset? now = null) =>
        TryDecrypt(ReadPacket(serialized), recipient, expectedSenderPublicKey, out text, out messageId, out receiptFor, now);

    internal static bool TryDecrypt(
        BluetoothTextMessagePacket? packet,
        DeviceIdentity recipient,
        string expectedSenderPublicKey,
        out string text,
        out Guid messageId,
        out Guid receiptFor,
        DateTimeOffset? now = null)
    {
        text = string.Empty;
        messageId = Guid.Empty;
        receiptFor = Guid.Empty;
        if (packet is null || string.IsNullOrWhiteSpace(expectedSenderPublicKey) || packet.MessageId == Guid.Empty ||
            !string.Equals(packet.SenderPublicKey, expectedSenderPublicKey, StringComparison.Ordinal) ||
            !string.Equals(packet.RecipientPublicKey, recipient.PublicKey, StringComparison.Ordinal) ||
            packet.Nonce is not { Length: NonceBytes } || packet.Tag is not { Length: TagBytes } ||
            packet.WrappedKey is not { Length: >= 128 and <= 1024 } ||
            packet.Ciphertext is not { Length: > 0 and <= MaximumTextBytes } ||
            packet.Signature is not { Length: >= 128 and <= 1024 })
        {
            return false;
        }

        var nowMilliseconds = (now ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        if (packet.SentAtUnixMilliseconds < nowMilliseconds - (long)MaximumClockSkew.TotalMilliseconds ||
            packet.SentAtUnixMilliseconds > nowMilliseconds + (long)MaximumClockSkew.TotalMilliseconds ||
            !DeviceDiscoverySignature.VerifyData(BuildSignedPayload(packet), packet.SenderPublicKey, packet.Signature))
        {
            return false;
        }

        byte[]? key = null;
        byte[]? plaintext = null;
        try
        {
            using var rsa = RSA.Create();
            rsa.ImportPkcs8PrivateKey(Convert.FromBase64String(recipient.PrivateKey), out _);
            key = rsa.Decrypt(packet.WrappedKey, RSAEncryptionPadding.OaepSHA256);
            if (key.Length != AesKeyBytes)
            {
                return false;
            }

            plaintext = new byte[packet.Ciphertext.Length];
            using (var aes = new AesGcm(key, TagBytes))
            {
                aes.Decrypt(packet.Nonce, packet.Ciphertext, packet.Tag, plaintext);
            }

            text = StrictUtf8.GetString(plaintext);
            messageId = packet.MessageId;
            receiptFor = packet.ReceiptFor;
            return !string.IsNullOrWhiteSpace(text);
        }
        catch (Exception exception) when (exception is CryptographicException or FormatException or ArgumentException)
        {
            text = string.Empty;
            messageId = Guid.Empty;
            return false;
        }
        finally
        {
            if (key is not null)
            {
                CryptographicOperations.ZeroMemory(key);
            }

            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    private static byte[] BuildSignedPayload(BluetoothTextMessagePacket packet)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(packet.Version);
        writer.Write(packet.SenderPublicKey);
        writer.Write(packet.RecipientPublicKey);
        writer.Write(packet.MessageId.ToByteArray());
        writer.Write(packet.ReceiptFor.ToByteArray());
        writer.Write(packet.SentAtUnixMilliseconds);
        WriteBytes(writer, packet.WrappedKey);
        WriteBytes(writer, packet.Nonce);
        WriteBytes(writer, packet.Ciphertext);
        WriteBytes(writer, packet.Tag);
        writer.Flush();
        return stream.ToArray();
    }

    private static void WriteBytes(BinaryWriter writer, byte[] bytes)
    {
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }
}
