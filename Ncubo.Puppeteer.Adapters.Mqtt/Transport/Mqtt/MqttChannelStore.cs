using System;
using System.IO;
using System.Text;
using Choreography.StageManager;

namespace Choreography.Transport.Mqtt
{
    // Persists what a resume needs, next to the Stage's state, so a channel
    // outlives the process that established it: the two topics, the two channel
    // keys and the broker. Also the invitations this node issued and is still
    // waiting on, with their private key, so a restarted inviter can wait on the
    // same invitation again (the Usher re-hosting a still-valid invitation).
    //
    // Files are written atomically (temp + rename). They hold the channel keys,
    // material as sensitive as the encrypted journal; they live under the same
    // trust boundary and deserve the same at-rest treatment.
    internal sealed class MqttChannelStore
    {
        private const byte FormatVersion = 1;
        private const string SubdirName = "mqtt-channels";

        internal static readonly MqttChannelStore Disabled = new MqttChannelStore();

        private readonly string directory;
        private readonly object writeLock = new object();

        private MqttChannelStore()
        {
            directory = string.Empty;
        }

        internal MqttChannelStore(string baseDirectory)
        {
            if (string.IsNullOrWhiteSpace(baseDirectory)) throw new ArgumentNullException(nameof(baseDirectory));
            directory = Path.Combine(baseDirectory, SubdirName);
        }

        internal bool IsEnabled => directory.Length > 0;

        internal sealed class ChannelRecord
        {
            internal bool IsInviter { get; init; }
            internal Guid Nonce { get; init; }
            internal string InboundTopic { get; init; }
            internal string OutboundTopic { get; init; }
            internal byte[] SendKey { get; init; }
            internal byte[] ReceiveKey { get; init; }
            internal MqttBrokerEndpoint Broker { get; init; }
        }

        internal sealed class PendingRecord
        {
            internal ChannelPurpose Purpose { get; init; }
            internal byte[] PublicKey { get; init; }
            internal byte[] PrivateKey { get; init; }
        }

        private string ChannelPath(PerformerId peer, ChannelPurpose purpose) => Path.Combine(directory, $"{peer.Value:N}-{(int)purpose}.mqch");
        private string PendingPath(Guid nonce) => Path.Combine(directory, $"pending-{nonce:N}.mqinv");

        internal void Save(PerformerId peer, ChannelPurpose purpose, ChannelRecord record)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));
            if (!IsEnabled) return;
            Write(ChannelPath(peer, purpose), writer =>
            {
                writer.Write(record.IsInviter);
                writer.Write(record.Nonce.ToByteArray());
                writer.Write(record.InboundTopic);
                writer.Write(record.OutboundTopic);
                WriteBytes(writer, record.SendKey);
                WriteBytes(writer, record.ReceiveKey);
                WriteBroker(writer, record.Broker);
            });
        }

        internal bool TryLoad(PerformerId peer, ChannelPurpose purpose, out ChannelRecord record)
        {
            record = null;
            if (!IsEnabled) return false;
            byte[] buffer = Read(ChannelPath(peer, purpose));
            if (buffer == null) return false;
            try
            {
                using var stream = new MemoryStream(buffer);
                using var reader = new BinaryReader(stream, Encoding.UTF8);
                if (reader.ReadByte() != FormatVersion) return false;
                record = new ChannelRecord
                {
                    IsInviter = reader.ReadBoolean(),
                    Nonce = new Guid(reader.ReadBytes(16)),
                    InboundTopic = reader.ReadString(),
                    OutboundTopic = reader.ReadString(),
                    SendKey = ReadBytes(reader),
                    ReceiveKey = ReadBytes(reader),
                    Broker = ReadBroker(reader)
                };
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is FormatException)
            {
                record = null;
                return false;
            }
        }

        internal void Remove(PerformerId peer, ChannelPurpose purpose)
        {
            if (!IsEnabled) return;
            Delete(ChannelPath(peer, purpose));
        }

        internal void SavePending(Guid nonce, PendingRecord record)
        {
            if (record == null) throw new ArgumentNullException(nameof(record));
            if (!IsEnabled) return;
            Write(PendingPath(nonce), writer =>
            {
                writer.Write((byte)record.Purpose);
                WriteBytes(writer, record.PublicKey);
                WriteBytes(writer, record.PrivateKey);
            });
        }

        internal bool TryLoadPending(Guid nonce, out PendingRecord record)
        {
            record = null;
            if (!IsEnabled) return false;
            byte[] buffer = Read(PendingPath(nonce));
            if (buffer == null) return false;
            try
            {
                using var stream = new MemoryStream(buffer);
                using var reader = new BinaryReader(stream, Encoding.UTF8);
                if (reader.ReadByte() != FormatVersion) return false;
                record = new PendingRecord
                {
                    Purpose = (ChannelPurpose)reader.ReadByte(),
                    PublicKey = ReadBytes(reader),
                    PrivateKey = ReadBytes(reader)
                };
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException)
            {
                record = null;
                return false;
            }
        }

        internal void RemovePending(Guid nonce)
        {
            if (!IsEnabled) return;
            Delete(PendingPath(nonce));
        }

        private void Write(string path, Action<BinaryWriter> body)
        {
            lock (writeLock)
            {
                Directory.CreateDirectory(directory);
                using var stream = new MemoryStream();
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
                {
                    writer.Write(FormatVersion);
                    body(writer);
                }
                string temp = path + ".tmp";
                File.WriteAllBytes(temp, stream.ToArray());
                File.Move(temp, path, overwrite: true);
            }
        }

        private byte[] Read(string path)
        {
            lock (writeLock)
            {
                return File.Exists(path) ? File.ReadAllBytes(path) : null;
            }
        }

        private void Delete(string path)
        {
            lock (writeLock)
            {
                if (File.Exists(path)) File.Delete(path);
            }
        }

        private static void WriteBytes(BinaryWriter writer, byte[] bytes)
        {
            if (bytes == null) throw new ArgumentNullException(nameof(bytes));
            writer.Write(bytes.Length);
            writer.Write(bytes);
        }

        private static byte[] ReadBytes(BinaryReader reader)
        {
            int length = reader.ReadInt32();
            if (length < 0 || length > 4096) throw new IOException("Implausible length in a channel record");
            return reader.ReadBytes(length);
        }

        private static void WriteBroker(BinaryWriter writer, MqttBrokerEndpoint broker)
        {
            if (broker == null) throw new ArgumentNullException(nameof(broker));
            writer.Write(broker.Host);
            writer.Write(broker.Port);
            writer.Write(broker.UseTls);
            writer.Write(broker.CertificateFingerprintSha256);
        }

        private static MqttBrokerEndpoint ReadBroker(BinaryReader reader)
        {
            string host = reader.ReadString();
            int port = reader.ReadInt32();
            bool tls = reader.ReadBoolean();
            string fingerprint = reader.ReadString();
            return new MqttBrokerEndpoint(host, port, tls, fingerprint);
        }
    }
}
