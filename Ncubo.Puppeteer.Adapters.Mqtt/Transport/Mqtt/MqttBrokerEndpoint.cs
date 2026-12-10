using System;
using System.Globalization;

namespace Choreography.Transport.Mqtt
{
    // Where a broker is and how to trust it. Shared between the options (the
    // broker this transport is configured with) and the invitation address (the
    // broker the inviter used), so a joiner can compare the two or adopt the
    // inviter's.
    internal sealed class MqttBrokerEndpoint : IEquatable<MqttBrokerEndpoint>
    {
        internal string Host { get; }
        internal int Port { get; }
        internal bool UseTls { get; }
        internal string CertificateFingerprintSha256 { get; }

        internal MqttBrokerEndpoint(string host, int port, bool useTls, string certificateFingerprintSha256)
        {
            if (string.IsNullOrWhiteSpace(host)) throw new ArgumentNullException(nameof(host));
            if (port <= 0 || port > 65535) throw new ArgumentException("Port must be a valid port", nameof(port));
            if (certificateFingerprintSha256 == null) throw new ArgumentNullException(nameof(certificateFingerprintSha256));
            Host = host;
            Port = port;
            UseTls = useTls;
            CertificateFingerprintSha256 = certificateFingerprintSha256.ToLowerInvariant();
        }

        internal static MqttBrokerEndpoint FromOptions(MqttTransportOptions options)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (!options.HasBroker) throw new InvalidOperationException("The transport was not configured with a broker");
            return new MqttBrokerEndpoint(options.BrokerHost, options.BrokerPort, options.UseTls, options.BrokerCertificateFingerprintSha256);
        }

        internal string Scheme => UseTls ? "mqtts" : "mqtt";

        internal string Authority => $"{Host}:{Port.ToString(CultureInfo.InvariantCulture)}";

        public bool Equals(MqttBrokerEndpoint other)
        {
            return other != null
                && string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase)
                && Port == other.Port
                && UseTls == other.UseTls;
        }

        public override bool Equals(object obj) => obj is MqttBrokerEndpoint other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Host.ToLowerInvariant(), Port, UseTls);

        public override string ToString() => $"{Scheme}://{Authority}";
    }
}
