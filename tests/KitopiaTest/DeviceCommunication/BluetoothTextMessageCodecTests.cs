using System.Text;
using System.Text.Json;
using Kitopia.Feature.DeviceCommunication.Discovery;
using Kitopia.Feature.DeviceCommunication.Identity;
using Kitopia.Feature.DeviceCommunication.Security;
using Kitopia.Feature.DeviceCommunication.Serialization;

namespace KitopiaTest.DeviceCommunication;

[TestClass]
public sealed class BluetoothTextMessageCodecTests
{
    private static readonly DeviceIdentity Sender = CreateIdentity();
    private static readonly DeviceIdentity Recipient = CreateIdentity();

    [TestMethod]
    public void Encrypt_UnicodeText_RoundTripsOnlyForIntendedRecipient()
    {
        const string text = "附近设备，离线聊天\nHello Bluetooth";
        var payload = BluetoothTextMessageCodec.Encrypt(text, Sender, Recipient.PublicKey);

        Assert.IsFalse(Encoding.UTF8.GetString(payload).Contains(text, StringComparison.Ordinal));
        Assert.IsTrue(BluetoothTextMessageCodec.TryGetSenderPublicKey(payload, out var sender));
        Assert.AreEqual(Sender.PublicKey, sender);
        Assert.IsTrue(BluetoothTextMessageCodec.TryDecrypt(payload, Recipient, Sender.PublicKey,
            out var decrypted, out var messageId, out _));
        Assert.AreEqual(text, decrypted);
        Assert.AreNotEqual(Guid.Empty, messageId);
        Assert.IsFalse(BluetoothTextMessageCodec.TryDecrypt(payload, Sender, Sender.PublicKey, out _, out _, out _));
        Assert.IsFalse(BluetoothTextMessageCodec.TryDecrypt(payload, Recipient, Recipient.PublicKey, out _, out _, out _));
    }

    [TestMethod]
    public void TryDecrypt_TamperedCiphertext_RejectsMessage()
    {
        var payload = BluetoothTextMessageCodec.Encrypt("secret", Sender, Recipient.PublicKey);
        var packet = JsonSerializer.Deserialize(payload,
            DeviceCommunicationJsonSerializerContext.Default.BluetoothTextMessagePacket)!;
        packet.Ciphertext[0] ^= 1;
        var tampered = JsonSerializer.SerializeToUtf8Bytes(packet,
            DeviceCommunicationJsonSerializerContext.Default.BluetoothTextMessagePacket);

        Assert.IsFalse(BluetoothTextMessageCodec.TryDecrypt(tampered, Recipient, Sender.PublicKey, out _, out _, out _));
    }

    [TestMethod]
    public void TryDecrypt_ExpiredOrFutureMessage_RejectsMessage()
    {
        var payload = BluetoothTextMessageCodec.Encrypt("secret", Sender, Recipient.PublicKey);
        Assert.IsFalse(BluetoothTextMessageCodec.TryDecrypt(payload, Recipient, Sender.PublicKey, out _, out _, out _,
            DateTimeOffset.UtcNow.AddMinutes(6)));
        Assert.IsFalse(BluetoothTextMessageCodec.TryDecrypt(payload, Recipient, Sender.PublicKey, out _, out _, out _,
            DateTimeOffset.UtcNow.AddMinutes(-6)));
    }

    [TestMethod]
    [DataRow("Nonce")]
    [DataRow("Tag")]
    [DataRow("WrappedKey")]
    [DataRow("Ciphertext")]
    [DataRow("Signature")]
    public void TryDecrypt_NullRequiredArray_RejectsWithoutThrowing(string property)
    {
        var payload = BluetoothTextMessageCodec.Encrypt("secret", Sender, Recipient.PublicKey);
        var node = System.Text.Json.Nodes.JsonNode.Parse(payload)!;
        node[property] = null;
        Assert.IsFalse(BluetoothTextMessageCodec.TryDecrypt(Encoding.UTF8.GetBytes(node.ToJsonString()), Recipient,
            Sender.PublicKey, out _, out _, out _));
    }

    [TestMethod]
    public void Receipt_IsRecipientBoundAndSigned()
    {
        var original = Guid.NewGuid();
        var payload = BluetoothTextMessageCodec.Encrypt("receipt", Sender, Recipient.PublicKey, receiptFor: original);
        Assert.IsTrue(BluetoothTextMessageCodec.TryDecrypt(payload, Recipient, Sender.PublicKey,
            out _, out _, out var receiptFor));
        Assert.AreEqual(original, receiptFor);
        var packet = JsonSerializer.Deserialize(payload, DeviceCommunicationJsonSerializerContext.Default.BluetoothTextMessagePacket)!;
        var forged = JsonSerializer.SerializeToUtf8Bytes(packet with { ReceiptFor = Guid.NewGuid() },
            DeviceCommunicationJsonSerializerContext.Default.BluetoothTextMessagePacket);
        Assert.IsFalse(BluetoothTextMessageCodec.TryDecrypt(forged, Recipient, Sender.PublicKey, out _, out _, out _));
    }

    [TestMethod]
    public void Encrypt_TextAtLimit_RoundTripsAndRejectsLargerText()
    {
        var text = new string('a', BluetoothTextMessageCodec.MaximumTextBytes);
        var payload = BluetoothTextMessageCodec.Encrypt(text, Sender, Recipient.PublicKey);
        Assert.IsTrue(payload.Length <= BluetoothTextMessageCodec.MaximumPacketBytes);
        Assert.IsTrue(BluetoothTextMessageCodec.TryDecrypt(payload, Recipient, Sender.PublicKey, out var actual, out _, out _));
        Assert.AreEqual(text, actual);
        Assert.ThrowsExactly<InvalidOperationException>(() =>
            BluetoothTextMessageCodec.Encrypt(text + "a", Sender, Recipient.PublicKey));
    }

    [TestMethod]
    public void TryDecrypt_MalformedOrOversizedPacket_RejectsWithoutThrowing()
    {
        Assert.IsFalse(BluetoothTextMessageCodec.TryDecrypt("not JSON"u8, Recipient, Sender.PublicKey, out _, out _, out _));
        Assert.IsFalse(BluetoothTextMessageCodec.TryGetSenderPublicKey("null"u8, out _));
        Assert.IsFalse(BluetoothTextMessageCodec.TryDecrypt(
            new byte[BluetoothTextMessageCodec.MaximumPacketBytes + 1], Recipient, Sender.PublicKey, out _, out _, out _));
    }

    internal static DeviceIdentity CreateIdentity()
    {
        var keys = DeviceDiscoverySignature.CreateKeyPair();
        return new DeviceIdentity(keys.PublicKey, keys.PrivateKey,
            DeviceDiscoverySignature.ComputePublicKeyHash(keys.PublicKey));
    }
}
