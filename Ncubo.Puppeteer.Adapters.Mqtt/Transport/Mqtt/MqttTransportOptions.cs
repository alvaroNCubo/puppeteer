using System;

namespace Choreography.Transport.Mqtt
{
    public sealed class MqttTransportOptions
    {
        // The broker this transport connects to. Empty means "adopt the broker of
        // the first invitation accepted": a joiner that only ever answers
        // invitations (the onboarding flow) does not need to be told the broker
        // twice, the share-link already names it. A transport that issues
        // invitations must name its broker here.
        public string BrokerHost { get; init; } = string.Empty;

        public int BrokerPort { get; init; } = 1883;

        public bool UseTls { get; init; } = false;

        // SHA-256 of the broker's TLS certificate, lowercase hex, for
        // trust-on-first-use pinning; empty means the system trust store decides.
        // Travels in the invitation so a joiner pins the same broker the inviter
        // trusts, the way the HTTPS transport carries its certificate fingerprint.
        public string BrokerCertificateFingerprintSha256 { get; init; } = string.Empty;

        // Broker credentials; empty means anonymous. Never the identity of the
        // Stage, which is its PerformerId and its channel keys; this is only the
        // broker's admission control.
        public string Username { get; init; } = string.Empty;

        public string Password { get; init; } = string.Empty;

        // First topic level for everything this transport publishes or
        // subscribes to, so several networks can share one broker.
        public string TopicRoot { get; init; } = "puppeteer";

        // How long the broker keeps this client's session (subscriptions and the
        // messages queued for them) while the client is away. This is the
        // store-and-forward window: a Stage down for longer than this loses what
        // its peers sent meanwhile.
        public TimeSpan SessionExpiry { get; init; } = TimeSpan.FromDays(7);

        // Bound on a single publish waiting for the broker's acknowledgement,
        // including any reconnection that has to happen first.
        public TimeSpan PublishTimeout { get; init; } = TimeSpan.FromSeconds(30);

        // Bound on a single attempt to connect to the broker. A path that drops
        // packets does not refuse a connect, it leaves it waiting; past this bound
        // the attempt is abandoned and the next one starts, so a broker that comes
        // back is reached within about this long instead of after the operating
        // system gives up on the attempt.
        public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

        // Where established channels (and issued invitations) are persisted so
        // they can be resumed after a process death. Empty disables resume; the
        // transport still works, channels just cannot outlive the process.
        public string PersistenceDirectory { get; init; } = string.Empty;

        internal bool HasBroker => !string.IsNullOrWhiteSpace(BrokerHost);
        internal bool HasPersistence => !string.IsNullOrWhiteSpace(PersistenceDirectory);

        internal void Validate()
        {
            if (BrokerHost == null) throw new ArgumentNullException(nameof(BrokerHost));
            if (BrokerPort <= 0 || BrokerPort > 65535) throw new ArgumentException("BrokerPort must be a valid port", nameof(BrokerPort));
            if (BrokerCertificateFingerprintSha256 == null) throw new ArgumentNullException(nameof(BrokerCertificateFingerprintSha256));
            if (Username == null) throw new ArgumentNullException(nameof(Username));
            if (Password == null) throw new ArgumentNullException(nameof(Password));
            if (string.IsNullOrWhiteSpace(TopicRoot)) throw new ArgumentException("TopicRoot is required", nameof(TopicRoot));
            if (TopicRoot.Contains('/') || TopicRoot.Contains('#') || TopicRoot.Contains('+'))
                throw new ArgumentException("TopicRoot must be a single topic level without wildcards", nameof(TopicRoot));
            if (SessionExpiry <= TimeSpan.Zero || SessionExpiry.TotalSeconds > uint.MaxValue)
                throw new ArgumentException("SessionExpiry must be positive and fit the MQTT session expiry interval", nameof(SessionExpiry));
            if (PublishTimeout <= TimeSpan.Zero) throw new ArgumentException("PublishTimeout must be positive", nameof(PublishTimeout));
            if (ConnectTimeout <= TimeSpan.Zero) throw new ArgumentException("ConnectTimeout must be positive", nameof(ConnectTimeout));
            if (PersistenceDirectory == null) throw new ArgumentNullException(nameof(PersistenceDirectory));
        }
    }
}
