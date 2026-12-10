using System;
using System.IO;
using System.Threading;
using N0.IrohNet;
using Puppeteer;

namespace Choreography.Transport.Iroh
{
    // The local iroh endpoint: a keypair (its EndpointId is the public key), a UDP
    // socket, and optionally a home relay. Peers dial the EndpointId; iroh finds
    // a path (direct, hole-punched, or through the relay) underneath.
    //
    // Every call here blocks the calling thread inside the FFI's tokio runtime.
    // The transport runs them on dedicated threads (accept loop) or via Task.Run
    // (bind, connect, refresh) so the async surface of IStageManagerTransport is kept.
    internal sealed unsafe class IrohEndpoint
    {
        private Endpoint* endpoint;
        private readonly byte[] alpn;
        private bool closed;

        // Public key of this endpoint, base32. What a peer dials.
        internal string EndpointId { get; }

        // Full dialing information (EndpointId + relay URL + direct addresses) as
        // the string form the FFI parses back. Refreshed on demand because the
        // direct addresses follow the host's network.
        internal string Ticket { get; private set; }

        private IrohEndpoint(Endpoint* endpoint, byte[] alpn, string endpointId, string ticket)
        {
            this.endpoint = endpoint;
            this.alpn = alpn;
            EndpointId = endpointId;
            Ticket = ticket;
        }

        // Binds a UDP socket on a random port. With the relay enabled it then
        // waits (bounded) until the endpoint has a home relay, so the first ticket
        // already carries a relay URL and a peer behind a different NAT can reach
        // us at once; without a relay it is reachable through direct addresses
        // only, which is the offline loopback case the tests run.
        internal static IrohEndpoint Bind(IrohTransportOptions options, byte[] alpn, IPuppeteerLogger logger)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (alpn == null) throw new ArgumentNullException(nameof(alpn));
            if (logger == null) throw new ArgumentNullException(nameof(logger));

            EndpointConfig config = iroh.endpoint_config_default();
            config.relay_mode = options.UseRelay ? RelayMode.RELAY_MODE_DEFAULT : RelayMode.RELAY_MODE_DISABLED;
            // With discovery off the invitation's ticket has to carry the full
            // dialing information; with DNS discovery on, the endpoint publishes
            // its own and resolves peers', so an EndpointId alone dials. Local
            // (mDNS) discovery is never enabled: it fails noisily on networks
            // without multicast and the ticket already covers the LAN case.
            config.discovery_cfg = options.UseDnsDiscovery
                ? DiscoveryConfig.DISCOVERY_CONFIG_D_N_S
                : DiscoveryConfig.DISCOVERY_CONFIG_NONE;
            fixed (byte* pointer = alpn)
            {
                iroh.endpoint_config_add_alpn(&config, IrohNative.Slice(pointer, alpn.Length));
            }
            if (options.HasSecretKey)
            {
                SecretKey* key = iroh.secret_key_default();
                byte[] encoded = IrohNative.NullTerminated(options.SecretKeyBase32);
                KeyResult keyResult;
                fixed (byte* pointer = encoded)
                {
                    keyResult = iroh.secret_key_from_base32(pointer, &key);
                }
                if ((byte)keyResult != 0)
                {
                    iroh.secret_key_free(key);
                    iroh.endpoint_config_free(config);
                    throw new ArgumentException("SecretKeyBase32 is not a valid iroh secret key", nameof(options));
                }
                // add_secret_key takes the Box by value: the config owns it now.
                iroh.endpoint_config_add_secret_key(&config, key);
            }

            Endpoint* created = iroh.endpoint_default();
            // Both socket addresses are consumed by bind; port 0 picks a free one.
            EndpointResult bindResult = iroh.endpoint_bind(&config, iroh.socket_addr_v4_default(),
                iroh.socket_addr_v6_default(), &created);
            iroh.endpoint_config_free(config);
            if (!IrohNative.IsOk(bindResult))
            {
                iroh.endpoint_free(created);
                throw new IOException($"iroh endpoint_bind failed: {bindResult}");
            }

            if (options.UseRelay)
            {
                EndpointResult online = iroh.endpoint_online(&created, (ulong)options.OnlineTimeout.TotalMilliseconds);
                if (!IrohNative.IsOk(online))
                    logger.Debug("[IrohTransport] No home relay within OnlineTimeout; the endpoint is reachable through direct addresses only until a relay connects.");
            }

            string ticket = ReadTicket(created);
            string endpointId = EndpointIdOfTicket(ticket);
            logger.Debug($"[IrohTransport] Endpoint bound: {endpointId}");
            return new IrohEndpoint(created, alpn, endpointId, ticket);
        }

        internal string RefreshTicket()
        {
            ThrowIfClosed();
            Ticket = ReadTicket(endpoint);
            return Ticket;
        }

        private static string ReadTicket(Endpoint* endpoint)
        {
            EndpointAddr address = iroh.endpoint_addr_default();
            EndpointResult result = iroh.endpoint_addr(&endpoint, &address);
            if (!IrohNative.IsOk(result))
            {
                iroh.endpoint_addr_free(address);
                throw new IOException($"iroh endpoint_addr failed: {result}");
            }
            string ticket = IrohNative.TakeRustString(iroh.endpoint_addr_as_str(&address));
            iroh.endpoint_addr_free(address);
            return ticket;
        }

        // Pure parsing, no network: the EndpointId a ticket points at. The
        // transport keys its connection pool by it.
        internal static string EndpointIdOfTicket(string ticket)
        {
            if (string.IsNullOrWhiteSpace(ticket)) throw new ArgumentNullException(nameof(ticket));
            EndpointAddr address = ParseTicket(ticket);
            string endpointId = IrohNative.TakeRustString(iroh.public_key_as_base32(&address.id));
            iroh.endpoint_addr_free(address);
            return endpointId;
        }

        private static EndpointAddr ParseTicket(string ticket)
        {
            EndpointAddr address = iroh.endpoint_addr_default();
            byte[] encoded = IrohNative.NullTerminated(ticket);
            AddrResult result;
            fixed (byte* pointer = encoded)
            {
                result = iroh.endpoint_addr_from_string(pointer, &address);
            }
            if ((byte)result != 0)
            {
                iroh.endpoint_addr_free(address);
                throw new ArgumentException($"Invalid iroh ticket: {result}", nameof(ticket));
            }
            return address;
        }

        // Blocks until the QUIC handshake with the peer completes (or iroh gives
        // up on every path). The ticket's EndpointAddr is consumed by the call.
        internal IrohConnection Connect(string ticket)
        {
            ThrowIfClosed();
            string remoteEndpointId = EndpointIdOfTicket(ticket);
            EndpointAddr address = ParseTicket(ticket);
            Endpoint* local = endpoint;
            Connection* created = iroh.connection_default();
            EndpointResult result;
            fixed (byte* pointer = alpn)
            {
                result = iroh.endpoint_connect(&local, IrohNative.Slice(pointer, alpn.Length), address, &created);
            }
            if (!IrohNative.IsOk(result))
            {
                iroh.connection_free(created);
                throw new IOException($"iroh endpoint_connect to {remoteEndpointId} failed: {result}");
            }
            return new IrohConnection(created, remoteEndpointId, isOutbound: true);
        }

        // Blocks until a peer completes a handshake with our ALPN. Returns null
        // when the attempt failed (unsolicited datagrams, ALPN mismatch) or the
        // endpoint was closed; the accept loop tells the two apart by its own
        // disposing flag. The FFI does not expose the authenticated remote
        // EndpointId of an accepted connection, so inbound connections are keyed
        // by a placeholder until the first stream's hello names the peer.
        internal IrohConnection Accept()
        {
            if (closed) return null;
            Endpoint* local = endpoint;
            Connection* created = iroh.connection_default();
            EndpointResult result;
            fixed (byte* pointer = alpn)
            {
                result = iroh.endpoint_accept(&local, IrohNative.Slice(pointer, alpn.Length), &created);
            }
            if (!IrohNative.IsOk(result))
            {
                iroh.connection_free(created);
                return null;
            }
            return new IrohConnection(created, string.Empty, isOutbound: false);
        }

        // Closes every connection, waits for them to drain and releases the
        // socket. Consumes the Box. PRECONDITION: no thread is blocked in Accept
        // on this endpoint. The FFI takes the endpoint's write lock here while
        // Accept holds a read lock for its whole wait, so calling this under a
        // blocked Accept never returns; see WakeAcceptLoop.
        internal void Close()
        {
            if (closed) return;
            closed = true;
            Endpoint* local = endpoint;
            endpoint = null;
            iroh.endpoint_close(local);
        }

        // Makes a blocked Accept return so the endpoint can be closed: a second,
        // throw-away endpoint on this host (no relay, direct addresses only)
        // dials the listener's own ticket. Accept hands the loop that connection,
        // the loop sees its disposing flag and exits, and Close can proceed. A
        // measured 35-150 ms on the development host.
        internal static void WakeAcceptLoop(string listenerTicket, byte[] alpn, IPuppeteerLogger logger)
        {
            if (string.IsNullOrWhiteSpace(listenerTicket)) throw new ArgumentNullException(nameof(listenerTicket));
            if (alpn == null) throw new ArgumentNullException(nameof(alpn));
            if (logger == null) throw new ArgumentNullException(nameof(logger));

            var pillOptions = new IrohTransportOptions { UseRelay = false };
            IrohEndpoint pill = Bind(pillOptions, alpn, logger);
            try
            {
                IrohConnection connection = pill.Connect(listenerTicket);
                connection.Close();
            }
            catch (IOException ex)
            {
                logger.Debug($"[IrohTransport] Wake-up dial failed; the accept loop may not exit: {ex.Message}");
            }
            finally
            {
                pill.Close();
            }
        }

        private void ThrowIfClosed()
        {
            if (closed) throw new ObjectDisposedException(nameof(IrohEndpoint));
        }
    }
}
