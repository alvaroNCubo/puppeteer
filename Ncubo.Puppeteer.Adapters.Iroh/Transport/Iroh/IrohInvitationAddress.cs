using System;
using System.Globalization;

namespace Choreography.Transport.Iroh
{
    // The transport-specific Address of a ConnectionInvitation:
    //
    //   iroh://{ticket}/{purposeByte}/{nonce}
    //
    // ticket  = the inviter's iroh dialing information in the FFI's own string
    //           form (base32, no '/' inside): EndpointId plus relay URL and direct
    //           addresses when issued by the inviter, or the EndpointId alone for
    //           a rendezvous that relies on DNS discovery.
    // purpose = the stream purpose (a ChannelPurpose, or the tell bus).
    // nonce   = single-use token the joiner echoes in the stream hello; the
    //           inviter matches it against the invitations it is waiting on.
    //
    // The Usher places this string in the share-link's `addr` field untouched.
    internal readonly struct IrohInvitationAddress
    {
        internal const string Scheme = "iroh://";

        internal string Ticket { get; }
        internal byte Purpose { get; }
        internal Guid Nonce { get; }

        internal IrohInvitationAddress(string ticket, byte purpose, Guid nonce)
        {
            if (string.IsNullOrWhiteSpace(ticket)) throw new ArgumentNullException(nameof(ticket));
            if (!IrohStreamPurpose.IsKnown(purpose)) throw new ArgumentException($"Unknown stream purpose {purpose}", nameof(purpose));
            if (nonce == Guid.Empty) throw new ArgumentException("Nonce cannot be empty", nameof(nonce));
            Ticket = ticket;
            Purpose = purpose;
            Nonce = nonce;
        }

        internal static string Format(string ticket, byte purpose, Guid nonce)
        {
            if (string.IsNullOrWhiteSpace(ticket)) throw new ArgumentNullException(nameof(ticket));
            if (ticket.Contains('/')) throw new ArgumentException("An iroh ticket never contains '/'", nameof(ticket));
            if (!IrohStreamPurpose.IsKnown(purpose)) throw new ArgumentException($"Unknown stream purpose {purpose}", nameof(purpose));
            if (nonce == Guid.Empty) throw new ArgumentException("Nonce cannot be empty", nameof(nonce));
            return $"{Scheme}{ticket}/{purpose.ToString(CultureInfo.InvariantCulture)}/{nonce:N}";
        }

        internal static string Format(string ticket, ChannelPurpose purpose, Guid nonce)
        {
            return Format(ticket, IrohStreamPurpose.Of(purpose), nonce);
        }

        internal static IrohInvitationAddress Parse(string address)
        {
            if (string.IsNullOrWhiteSpace(address)) throw new ArgumentNullException(nameof(address));
            if (!address.StartsWith(Scheme, StringComparison.Ordinal))
                throw new ArgumentException($"Invitation address must start with {Scheme}", nameof(address));

            string[] parts = address.Substring(Scheme.Length).Split('/');
            if (parts.Length != 3)
                throw new ArgumentException("Invitation address must be iroh://{ticket}/{purpose}/{nonce}", nameof(address));
            if (parts[0].Length == 0)
                throw new ArgumentException("Invitation address carries an empty ticket", nameof(address));
            if (!byte.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out byte purpose)
                || !IrohStreamPurpose.IsKnown(purpose))
                throw new ArgumentException($"Invitation address carries an unknown purpose: {parts[1]}", nameof(address));
            if (!Guid.TryParseExact(parts[2], "N", out Guid nonce) || nonce == Guid.Empty)
                throw new ArgumentException("Invitation address carries an invalid nonce", nameof(address));

            return new IrohInvitationAddress(parts[0], purpose, nonce);
        }
    }
}
