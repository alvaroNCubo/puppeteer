using System;
using System.IO;
using System.Text;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Modes;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Choreography.Transport.Mqtt
{
    // End-to-end encryption of one channel. The broker is a store-and-forward
    // intermediary that sees topics and timing; it must not see frames. Each
    // channel gets its own keys:
    //
    //   shared  = X25519(own private, peer public)
    //   keys    = HKDF-SHA256(shared, salt = channel nonce, info = "puppeteer-mqtt/1")
    //             -> 32 bytes for frames towards the joiner, 32 towards the inviter
    //   frame   = version (1) | nonce (12, random) | ChaCha20-Poly1305(plaintext)
    //             with the topic as associated data
    //
    // The inviter's public key travels in the invitation and the joiner's in its
    // hello, so both sides derive the same two keys without a second round trip;
    // the joiner can therefore send to an inviter that is offline. Nonces are
    // random rather than counters because frames may be redelivered by the
    // broker (QoS 1) and channels resume across process deaths, where a counter
    // would have to be persisted after every send to stay unique.
    //
    // The keys authenticate frames on the channel, not the peer's identity: an
    // invitation is a bearer token, whoever holds it can join, exactly as with
    // the other transports. The Usher's signed join request is what binds a
    // PerformerId to a key pair.
    internal sealed class ChannelCipher
    {
        internal const int PublicKeyLength = 32;
        internal const int PrivateKeyLength = 32;
        internal const int KeyLength = 32;
        internal const int NonceLength = 12;
        internal const int TagLength = 16;
        internal const byte FrameVersion = 1;

        private static readonly byte[] Info = Encoding.ASCII.GetBytes("puppeteer-mqtt/1");
        private static readonly SecureRandom Random = new SecureRandom();

        private readonly byte[] sendKey;
        private readonly byte[] receiveKey;

        private ChannelCipher(byte[] sendKey, byte[] receiveKey)
        {
            this.sendKey = sendKey;
            this.receiveKey = receiveKey;
        }

        internal static (byte[] PublicKey, byte[] PrivateKey) GenerateKeyPair()
        {
            var generator = new X25519KeyPairGenerator();
            generator.Init(new X25519KeyGenerationParameters(Random));
            AsymmetricCipherKeyPair pair = generator.GenerateKeyPair();
            return (((X25519PublicKeyParameters)pair.Public).GetEncoded(), ((X25519PrivateKeyParameters)pair.Private).GetEncoded());
        }

        // Derives the two directional keys and returns the cipher for this side.
        internal static ChannelCipher Derive(byte[] ownPrivateKey, byte[] peerPublicKey, Guid channelNonce, bool isInviter)
        {
            if (ownPrivateKey == null) throw new ArgumentNullException(nameof(ownPrivateKey));
            if (peerPublicKey == null) throw new ArgumentNullException(nameof(peerPublicKey));
            if (ownPrivateKey.Length != PrivateKeyLength) throw new ArgumentException("Private key has the wrong length", nameof(ownPrivateKey));
            if (peerPublicKey.Length != PublicKeyLength) throw new ArgumentException("Public key has the wrong length", nameof(peerPublicKey));
            if (channelNonce == Guid.Empty) throw new ArgumentException("Channel nonce cannot be empty", nameof(channelNonce));

            var agreement = new X25519Agreement();
            agreement.Init(new X25519PrivateKeyParameters(ownPrivateKey, 0));
            byte[] shared = new byte[agreement.AgreementSize];
            agreement.CalculateAgreement(new X25519PublicKeyParameters(peerPublicKey, 0), shared, 0);

            var hkdf = new HkdfBytesGenerator(new Sha256Digest());
            hkdf.Init(new HkdfParameters(shared, channelNonce.ToByteArray(), Info));
            byte[] material = new byte[2 * KeyLength];
            hkdf.GenerateBytes(material, 0, material.Length);
            Array.Clear(shared, 0, shared.Length);

            byte[] towardsJoiner = material.AsSpan(0, KeyLength).ToArray();
            byte[] towardsInviter = material.AsSpan(KeyLength, KeyLength).ToArray();
            return isInviter ? new ChannelCipher(towardsJoiner, towardsInviter) : new ChannelCipher(towardsInviter, towardsJoiner);
        }

        // Rebuilds a cipher from persisted keys (channel resume).
        internal static ChannelCipher FromKeys(byte[] sendKey, byte[] receiveKey)
        {
            if (sendKey == null) throw new ArgumentNullException(nameof(sendKey));
            if (receiveKey == null) throw new ArgumentNullException(nameof(receiveKey));
            if (sendKey.Length != KeyLength || receiveKey.Length != KeyLength) throw new ArgumentException("Channel keys have the wrong length");
            return new ChannelCipher((byte[])sendKey.Clone(), (byte[])receiveKey.Clone());
        }

        internal byte[] SendKey => (byte[])sendKey.Clone();
        internal byte[] ReceiveKey => (byte[])receiveKey.Clone();

        internal byte[] Seal(ReadOnlySpan<byte> plaintext, string topic)
        {
            if (topic == null) throw new ArgumentNullException(nameof(topic));
            byte[] nonce = new byte[NonceLength];
            Random.NextBytes(nonce);

            var cipher = new ChaCha20Poly1305();
            cipher.Init(true, new AeadParameters(new KeyParameter(sendKey), TagLength * 8, nonce, Encoding.UTF8.GetBytes(topic)));
            byte[] input = plaintext.ToArray();
            byte[] frame = new byte[1 + NonceLength + cipher.GetOutputSize(input.Length)];
            frame[0] = FrameVersion;
            nonce.CopyTo(frame, 1);
            int written = cipher.ProcessBytes(input, 0, input.Length, frame, 1 + NonceLength);
            cipher.DoFinal(frame, 1 + NonceLength + written);
            return frame;
        }

        // Throws IOException on a frame that does not authenticate: a foreign
        // publisher on the topic, a corrupted record, or a key mismatch.
        internal byte[] Open(ReadOnlySpan<byte> frame, string topic)
        {
            if (topic == null) throw new ArgumentNullException(nameof(topic));
            if (frame.Length < 1 + NonceLength + TagLength) throw new IOException("Encrypted frame is too short");
            if (frame[0] != FrameVersion) throw new IOException($"Unsupported encrypted frame version {frame[0]}");

            byte[] nonce = frame.Slice(1, NonceLength).ToArray();
            byte[] body = frame.Slice(1 + NonceLength).ToArray();
            var cipher = new ChaCha20Poly1305();
            cipher.Init(false, new AeadParameters(new KeyParameter(receiveKey), TagLength * 8, nonce, Encoding.UTF8.GetBytes(topic)));
            byte[] output = new byte[cipher.GetOutputSize(body.Length)];
            try
            {
                int written = cipher.ProcessBytes(body, 0, body.Length, output, 0);
                cipher.DoFinal(output, written);
            }
            catch (InvalidCipherTextException ex)
            {
                throw new IOException("Encrypted frame failed authentication", ex);
            }
            return output;
        }
    }
}
