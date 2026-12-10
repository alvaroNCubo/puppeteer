using System;
using N0.IrohNet;

namespace Choreography.Transport.Iroh
{
    // The iroh identity of an endpoint is an Ed25519 keypair: the EndpointId is
    // the public key (base32), and whoever holds the secret key IS that endpoint.
    // A host that wants a Stage to be reachable under a known EndpointId across
    // restarts generates a secret key once, persists it, and passes it through
    // IrohTransportOptions.SecretKeyBase32; peers derive everything they need
    // from the public half.
    public static unsafe class IrohEndpointIdentity
    {
        public const int PublicKeyLength = 32;

        public static string GenerateSecretKeyBase32()
        {
            SecretKey* key = iroh.secret_key_generate();
            string encoded = IrohNative.TakeRustString(iroh.secret_key_as_base32(key));
            iroh.secret_key_free(key);
            return encoded;
        }

        public static string EndpointIdOf(string secretKeyBase32)
        {
            if (string.IsNullOrWhiteSpace(secretKeyBase32)) throw new ArgumentNullException(nameof(secretKeyBase32));

            SecretKey* key = iroh.secret_key_default();
            byte[] encoded = IrohNative.NullTerminated(secretKeyBase32);
            KeyResult result;
            fixed (byte* pointer = encoded)
            {
                result = iroh.secret_key_from_base32(pointer, &key);
            }
            if ((byte)result != 0)
            {
                iroh.secret_key_free(key);
                throw new ArgumentException("Not a valid iroh secret key", nameof(secretKeyBase32));
            }
            PublicKey publicKey = iroh.secret_key_public(key);
            string endpointId = IrohNative.TakeRustString(iroh.public_key_as_base32(&publicKey));
            iroh.public_key_free(publicKey);
            iroh.secret_key_free(key);
            return endpointId;
        }

        // The raw 32-byte public key behind an EndpointId, for hosts that derive
        // other identifiers from it (a PerformerId, for one).
        public static byte[] PublicKeyBytesOf(string endpointId)
        {
            PublicKey publicKey = ParsePublicKey(endpointId);
            byte[] bytes = new byte[PublicKeyLength];
            for (int i = 0; i < PublicKeyLength; i++)
                bytes[i] = publicKey.key.idx[i];
            iroh.public_key_free(publicKey);
            return bytes;
        }

        // A ticket that names the endpoint and nothing else: no relay URL, no
        // direct addresses. Dialing it only works when both peers run with
        // UseDnsDiscovery, which is what lets two Stages that know each other's
        // EndpointId meet without exchanging anything else.
        public static string TicketOf(string endpointId)
        {
            PublicKey publicKey = ParsePublicKey(endpointId);
            // endpoint_addr_new takes the key by value; the address owns it now.
            EndpointAddr address = iroh.endpoint_addr_new(publicKey);
            string ticket = IrohNative.TakeRustString(iroh.endpoint_addr_as_str(&address));
            iroh.endpoint_addr_free(address);
            return ticket;
        }

        private static PublicKey ParsePublicKey(string endpointId)
        {
            if (string.IsNullOrWhiteSpace(endpointId)) throw new ArgumentNullException(nameof(endpointId));

            PublicKey publicKey = iroh.public_key_default();
            byte[] encoded = IrohNative.NullTerminated(endpointId);
            KeyResult result;
            fixed (byte* pointer = encoded)
            {
                result = iroh.public_key_from_base32(pointer, &publicKey);
            }
            if ((byte)result != 0)
            {
                iroh.public_key_free(publicKey);
                throw new ArgumentException("Not a valid iroh EndpointId", nameof(endpointId));
            }
            return publicKey;
        }
    }
}
