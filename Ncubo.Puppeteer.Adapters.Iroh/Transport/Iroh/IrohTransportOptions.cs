using System;

namespace Choreography.Transport.Iroh
{
    public sealed class IrohTransportOptions
    {
        // True: the endpoint joins the default public relay map, so a peer that
        // cannot be reached directly is reached through a relay and hole punching
        // upgrades the path afterwards. False: direct addresses only, which is
        // enough on one host or one LAN and needs no network access at all.
        // The binding exposes no way to name a private relay; that is an upstream
        // gap in the C FFI, not a choice made here.
        public bool UseRelay { get; init; } = true;

        // True: the endpoint publishes its dialing information (relay URL and
        // direct addresses) to the public iroh DNS under its EndpointId and
        // resolves peers' information the same way, so a peer can be dialed from
        // its EndpointId ALONE (see IrohTransport.CreateRendezvousInvitation).
        // False, the default: nothing is published and the invitation's ticket
        // must carry the full dialing information, which the Usher flow does.
        // Publishing makes the EndpointId's reachability public knowledge; keep it
        // off unless peers really need to find each other by key.
        public bool UseDnsDiscovery { get; init; } = false;

        // Base32 iroh secret key. Empty means a fresh keypair per endpoint, so the
        // EndpointId changes on every start; a host that wants a Stage to keep its
        // EndpointId across restarts persists the key next to the Stage state and
        // passes it here. The Usher invitation carries the current ticket either
        // way, so a stable key is a convenience for peers that reconnect out of
        // band, not a requirement of the handshake.
        public string SecretKeyBase32 { get; init; } = string.Empty;

        // How long Bind waits for a home relay before giving up on the relay for
        // the first ticket (the relay may still connect later).
        public TimeSpan OnlineTimeout { get; init; } = TimeSpan.FromSeconds(15);

        // Bound on the per-stream hello/ack exchange that opens a channel.
        public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(15);

        // Bound on a single frame write; a peer that stops reading for this long
        // gets its channel disconnected instead of stalling the sender forever.
        public TimeSpan SendTimeout { get; init; } = TimeSpan.FromSeconds(30);

        internal bool HasSecretKey => !string.IsNullOrWhiteSpace(SecretKeyBase32);

        internal void Validate()
        {
            if (OnlineTimeout <= TimeSpan.Zero) throw new ArgumentException("OnlineTimeout must be positive", nameof(OnlineTimeout));
            if (HandshakeTimeout <= TimeSpan.Zero) throw new ArgumentException("HandshakeTimeout must be positive", nameof(HandshakeTimeout));
            if (SendTimeout <= TimeSpan.Zero) throw new ArgumentException("SendTimeout must be positive", nameof(SendTimeout));
            if (SecretKeyBase32 == null) throw new ArgumentNullException(nameof(SecretKeyBase32));
        }
    }
}
