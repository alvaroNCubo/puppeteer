using System;
using System.Globalization;

namespace Choreography.Transport.Mqtt
{
    // The transport-specific Address of a ConnectionInvitation:
    //
    //   mqtt[s]://{host}:{port}/{root}/{nonce}/{purposeByte}/{inviterKey}[?fp={sha256}]
    //
    // root       = the inviter's TopicRoot; the channel's two topics hang below
    //              it as {root}/{nonce}/i (towards the inviter) and
    //              {root}/{nonce}/j (towards the joiner).
    // nonce      = the channel identifier, fresh per invitation; the joiner's
    //              hello echoes it and the inviter matches it against the
    //              invitations it issued.
    // inviterKey = the inviter's X25519 public key for this channel, base64url,
    //              so the joiner can derive the channel keys and start sending
    //              at once, even to an inviter that is offline.
    // fp         = SHA-256 of the broker's TLS certificate to pin (mqtts only).
    //
    // The Usher places this string in the share-link's `addr` field untouched.
    internal readonly struct MqttInvitationAddress
    {
        internal MqttBrokerEndpoint Broker { get; }
        internal string TopicRoot { get; }
        internal Guid Nonce { get; }
        internal ChannelPurpose Purpose { get; }
        internal byte[] InviterPublicKey { get; }

        internal MqttInvitationAddress(MqttBrokerEndpoint broker, string topicRoot, Guid nonce, ChannelPurpose purpose, byte[] inviterPublicKey)
        {
            if (broker == null) throw new ArgumentNullException(nameof(broker));
            if (string.IsNullOrWhiteSpace(topicRoot)) throw new ArgumentNullException(nameof(topicRoot));
            if (nonce == Guid.Empty) throw new ArgumentException("Nonce cannot be empty", nameof(nonce));
            if (inviterPublicKey == null) throw new ArgumentNullException(nameof(inviterPublicKey));
            if (inviterPublicKey.Length != ChannelCipher.PublicKeyLength) throw new ArgumentException("Inviter public key has the wrong length", nameof(inviterPublicKey));
            Broker = broker;
            TopicRoot = topicRoot;
            Nonce = nonce;
            Purpose = purpose;
            InviterPublicKey = inviterPublicKey;
        }

        internal string Format()
        {
            string address = $"{Broker.Scheme}://{Broker.Authority}/{TopicRoot}/{Nonce:N}/{((byte)Purpose).ToString(CultureInfo.InvariantCulture)}/{Base64Url.Encode(InviterPublicKey)}";
            if (Broker.UseTls && Broker.CertificateFingerprintSha256.Length > 0)
                address += "?fp=" + Broker.CertificateFingerprintSha256;
            return address;
        }

        internal static MqttInvitationAddress Parse(string address)
        {
            if (string.IsNullOrWhiteSpace(address)) throw new ArgumentNullException(nameof(address));
            if (!Uri.TryCreate(address, UriKind.Absolute, out Uri uri))
                throw new ArgumentException("Invitation address is not a valid URI", nameof(address));

            bool tls;
            if (uri.Scheme == "mqtt") tls = false;
            else if (uri.Scheme == "mqtts") tls = true;
            else throw new ArgumentException($"Invitation address must use mqtt:// or mqtts://, got {uri.Scheme}", nameof(address));

            if (uri.Port <= 0) throw new ArgumentException("Invitation address must name the broker port", nameof(address));

            string[] parts = uri.AbsolutePath.Trim('/').Split('/');
            if (parts.Length != 4)
                throw new ArgumentException("Invitation address must be mqtt://host:port/{root}/{nonce}/{purpose}/{inviterKey}", nameof(address));
            if (!Guid.TryParseExact(parts[1], "N", out Guid nonce) || nonce == Guid.Empty)
                throw new ArgumentException("Invitation address carries an invalid nonce", nameof(address));
            if (!byte.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out byte purposeByte)
                || !Enum.IsDefined(typeof(ChannelPurpose), purposeByte))
                throw new ArgumentException($"Invitation address carries an unknown purpose: {parts[2]}", nameof(address));
            byte[] inviterKey;
            try { inviterKey = Base64Url.Decode(parts[3]); }
            catch (FormatException ex) { throw new ArgumentException("Invitation address carries an invalid inviter key", nameof(address), ex); }
            if (inviterKey.Length != ChannelCipher.PublicKeyLength)
                throw new ArgumentException("Invitation address carries an inviter key of the wrong length", nameof(address));

            string fingerprint = string.Empty;
            string query = uri.Query.TrimStart('?');
            foreach (string pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq > 0 && pair.Substring(0, eq) == "fp") fingerprint = Uri.UnescapeDataString(pair.Substring(eq + 1));
            }

            var broker = new MqttBrokerEndpoint(uri.Host, uri.Port, tls, fingerprint);
            return new MqttInvitationAddress(broker, parts[0], nonce, (ChannelPurpose)purposeByte, inviterKey);
        }
    }

    // RFC 4648 section 5, no padding. Private to the adapter so it does not
    // collide with the same helper elsewhere.
    internal static class Base64Url
    {
        internal static string Encode(byte[] data)
        {
            if (data == null) throw new ArgumentNullException(nameof(data));
            return Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        internal static byte[] Decode(string text)
        {
            if (text == null) throw new ArgumentNullException(nameof(text));
            string b64 = text.Replace('-', '+').Replace('_', '/');
            switch (b64.Length % 4)
            {
                case 2: b64 += "=="; break;
                case 3: b64 += "="; break;
                case 1: throw new FormatException("Invalid base64url length");
            }
            return Convert.FromBase64String(b64);
        }
    }
}
