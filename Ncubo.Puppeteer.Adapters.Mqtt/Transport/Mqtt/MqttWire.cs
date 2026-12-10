using System;
using System.IO;
using Choreography.StageManager;

namespace Choreography.Transport.Mqtt
{
    // Topic layout and the one plaintext message of the protocol.
    //
    //   {root}/{nonce}/i   frames towards the inviter (the joiner publishes here)
    //   {root}/{nonce}/j   frames towards the joiner (the inviter publishes here)
    //   {root}/bus/{topic} the tell bus (IrohMessageBroker's sibling over MQTT)
    //
    // The joiner's first publication on the inviter's topic is the hello, sent in
    // the clear because everything in it is public: it names the channel, the
    // joiner's PerformerId (self-asserted, as with every transport) and the
    // joiner's X25519 public key, from which the inviter derives the channel
    // keys. Every later frame on either topic is a ChannelCipher frame, told
    // apart from a hello by its first byte.
    internal static class MqttWire
    {
        internal const byte HelloMarker = (byte)'H';
        internal const byte HelloVersion = 1;
        internal const int HelloLength = 1 + 1 + 1 + 16 + 16 + ChannelCipher.PublicKeyLength;

        internal static string ToInviter(string topicRoot, Guid nonce)
        {
            if (string.IsNullOrWhiteSpace(topicRoot)) throw new ArgumentNullException(nameof(topicRoot));
            return $"{topicRoot}/{nonce:N}/i";
        }

        internal static string ToJoiner(string topicRoot, Guid nonce)
        {
            if (string.IsNullOrWhiteSpace(topicRoot)) throw new ArgumentNullException(nameof(topicRoot));
            return $"{topicRoot}/{nonce:N}/j";
        }

        internal static string BusTopic(string topicRoot, string busTopic)
        {
            if (string.IsNullOrWhiteSpace(topicRoot)) throw new ArgumentNullException(nameof(topicRoot));
            if (string.IsNullOrWhiteSpace(busTopic)) throw new ArgumentNullException(nameof(busTopic));
            if (busTopic.Contains('#') || busTopic.Contains('+'))
                throw new ArgumentException("A bus topic cannot contain MQTT wildcards", nameof(busTopic));
            return $"{topicRoot}/bus/{busTopic}";
        }

        internal static bool IsHello(byte[] payload)
        {
            if (payload == null) throw new ArgumentNullException(nameof(payload));
            return payload.Length == HelloLength && payload[0] == HelloMarker;
        }

        internal static byte[] EncodeHello(ChannelPurpose purpose, Guid nonce, PerformerId joinerId, byte[] joinerPublicKey)
        {
            if (nonce == Guid.Empty) throw new ArgumentException("Nonce cannot be empty", nameof(nonce));
            if (joinerPublicKey == null) throw new ArgumentNullException(nameof(joinerPublicKey));
            if (joinerPublicKey.Length != ChannelCipher.PublicKeyLength) throw new ArgumentException("Joiner public key has the wrong length", nameof(joinerPublicKey));

            byte[] hello = new byte[HelloLength];
            hello[0] = HelloMarker;
            hello[1] = HelloVersion;
            hello[2] = (byte)purpose;
            nonce.TryWriteBytes(hello.AsSpan(3, 16));
            joinerId.ToBytes().CopyTo(hello, 19);
            joinerPublicKey.CopyTo(hello, 35);
            return hello;
        }

        internal static (ChannelPurpose Purpose, Guid Nonce, PerformerId JoinerId, byte[] JoinerPublicKey) DecodeHello(byte[] hello)
        {
            if (hello == null) throw new ArgumentNullException(nameof(hello));
            if (!IsHello(hello)) throw new IOException("Not a channel hello");
            if (hello[1] != HelloVersion) throw new IOException($"Unsupported hello version {hello[1]}");
            if (!Enum.IsDefined(typeof(ChannelPurpose), hello[2])) throw new IOException($"Hello names an unknown purpose {hello[2]}");

            var purpose = (ChannelPurpose)hello[2];
            var nonce = new Guid(hello.AsSpan(3, 16));
            var joinerId = PerformerId.From(hello.AsSpan(19, 16).ToArray());
            byte[] key = hello.AsSpan(35, ChannelCipher.PublicKeyLength).ToArray();
            return (purpose, nonce, joinerId, key);
        }
    }
}
