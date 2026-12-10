using System;
using System.IO;
using N0.IrohNet;

namespace Choreography.Transport.Iroh
{
    // One QUIC connection to one peer. The transport opens a bidirectional stream
    // on it per ChannelPurpose, so the four Stage channels between two peers ride
    // a single connection and a single hole-punched path.
    //
    // Two lifetimes, decided by who dialed:
    //   - Outbound (this side dialed): the transport pools it by the remote
    //     EndpointId, opens streams on it, and closes it on dispose.
    //   - Inbound (the peer dialed): a dedicated thread blocks in AcceptBi for the
    //     connection's whole life and is the ONLY thread allowed to release it,
    //     after AcceptBi has returned. Releasing it from anywhere else while that
    //     thread is blocked would free the Box under a live Rust guard.
    internal sealed unsafe class IrohConnection
    {
        private Connection* connection;
        private readonly object gate = new object();
        private bool released;

        internal string RemoteEndpointId { get; }
        internal bool IsOutbound { get; }

        internal IrohConnection(Connection* connection, string remoteEndpointId, bool isOutbound)
        {
            if (connection == null) throw new ArgumentNullException(nameof(connection));
            if (remoteEndpointId == null) throw new ArgumentNullException(nameof(remoteEndpointId));
            this.connection = connection;
            RemoteEndpointId = remoteEndpointId;
            IsOutbound = isOutbound;
        }

        // Blocks until the peer has stream credit for us (immediate on a healthy
        // connection). Serialised with Close through the gate so a dispose that
        // races an open never consumes the Box mid-call.
        internal IrohStream OpenBi()
        {
            lock (gate)
            {
                if (released) throw new IOException("The connection is closed");
                Connection* local = connection;
                SendStream* send = iroh.send_stream_default();
                RecvStream* recv = iroh.recv_stream_default();
                EndpointResult result = iroh.connection_open_bi(&local, &send, &recv);
                if (!IrohNative.IsOk(result))
                {
                    iroh.send_stream_free(send);
                    iroh.recv_stream_free(recv);
                    throw new IOException($"iroh connection_open_bi failed: {result}");
                }
                return new IrohStream(send, recv);
            }
        }

        // Blocks until the peer opens a stream. Returns null once the connection
        // is gone (peer closed it, endpoint shut down): the accept loop's exit
        // signal. Only the inbound owner thread calls this.
        internal IrohStream AcceptBi()
        {
            if (released) return null;
            Connection* local = connection;
            SendStream* send = iroh.send_stream_default();
            RecvStream* recv = iroh.recv_stream_default();
            EndpointResult result = iroh.connection_accept_bi(&local, &send, &recv);
            if (!IrohNative.IsOk(result))
            {
                iroh.send_stream_free(send);
                iroh.recv_stream_free(recv);
                return null;
            }
            return new IrohStream(send, recv);
        }

        internal ulong RoundTripMilliseconds
        {
            get
            {
                lock (gate)
                {
                    if (released) return 0;
                    Connection* local = connection;
                    return iroh.connection_rtt(&local);
                }
            }
        }

        // Closes the connection towards the peer and consumes the Box. Outbound
        // connections only; the gate guarantees no OpenBi is in flight.
        internal void Close()
        {
            lock (gate)
            {
                if (released) return;
                released = true;
                Connection* local = connection;
                connection = null;
                iroh.connection_close(local);
            }
        }

        // Frees a Box whose connection is already closed. Inbound connections end
        // here, on their owner thread, once AcceptBi has reported the closure.
        internal void Release()
        {
            lock (gate)
            {
                if (released) return;
                released = true;
                Connection* local = connection;
                connection = null;
                iroh.connection_free(local);
            }
        }
    }
}
