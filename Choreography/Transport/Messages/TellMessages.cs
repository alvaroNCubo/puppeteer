using System;
using System.IO;
using Choreography.StageManager;

namespace Choreography.Transport
{
	// A tell crossing a Stage channel. It carries the envelope's logical fields --
	// never an address: which peer this channel reaches is the transport's binding,
	// and the sentence says only whom the sender addressed.
	//
	// The payload is the encoded `with` values, the same shape the brokered binding
	// puts on the wire, so the two transports agree on what a tell's body is.
	public sealed class TellUtterance : StageManagerMessage
	{
		public override StageManagerMessageType MessageType => StageManagerMessageType.TellUtterance;

		public string EnvelopeId { get; private set; }
		public string MessageName { get; private set; }
		public string Addressee { get; private set; }
		public string AddresseeInstanceId { get; private set; }
		public string Body { get; private set; }
		public string Check { get; private set; }
		public string TraceParent { get; private set; }

		public TellUtterance(
			PerformerId senderId,
			string envelopeId,
			string messageName,
			string addressee,
			string addresseeInstanceId,
			string body,
			string check,
			string traceParent) : base(senderId)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(envelopeId);
			ArgumentException.ThrowIfNullOrWhiteSpace(messageName);
			ArgumentException.ThrowIfNullOrWhiteSpace(addressee);

			EnvelopeId = envelopeId;
			MessageName = messageName;
			Addressee = addressee;
			AddresseeInstanceId = addresseeInstanceId ?? string.Empty;
			Body = body ?? string.Empty;
			Check = check ?? string.Empty;
			TraceParent = traceParent ?? string.Empty;
		}

		internal TellUtterance(PerformerId senderId, DateTime ts) : base(senderId, ts) { }

		protected override void WritePayload(BinaryWriter writer)
		{
			writer.Write(EnvelopeId);
			writer.Write(MessageName);
			writer.Write(Addressee);
			writer.Write(AddresseeInstanceId);
			writer.Write(Body);
			writer.Write(Check);
			writer.Write(TraceParent);
		}

		protected override void ReadPayload(BinaryReader reader)
		{
			EnvelopeId = reader.ReadString();
			MessageName = reader.ReadString();
			Addressee = reader.ReadString();
			AddresseeInstanceId = reader.ReadString();
			Body = reader.ReadString();
			Check = reader.ReadString();
			TraceParent = reader.ReadString();
		}
	}

	// The hearer's acknowledgement: the utterance ARRIVED. It says nothing about what
	// the hearer did with it -- a tell is an assertive, and an assertive is satisfied
	// by being heard.
	public sealed class TellUtteranceAck : StageManagerMessage
	{
		public override StageManagerMessageType MessageType => StageManagerMessageType.TellUtteranceAck;

		public string EnvelopeId { get; private set; }
		public string Addressee { get; private set; }
		public string AddresseeInstanceId { get; private set; }

		public TellUtteranceAck(PerformerId senderId, string envelopeId, string addressee, string addresseeInstanceId)
			: base(senderId)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(envelopeId);

			EnvelopeId = envelopeId;
			Addressee = addressee ?? string.Empty;
			AddresseeInstanceId = addresseeInstanceId ?? string.Empty;
		}

		internal TellUtteranceAck(PerformerId senderId, DateTime ts) : base(senderId, ts) { }

		protected override void WritePayload(BinaryWriter writer)
		{
			writer.Write(EnvelopeId);
			writer.Write(Addressee);
			writer.Write(AddresseeInstanceId);
		}

		protected override void ReadPayload(BinaryReader reader)
		{
			EnvelopeId = reader.ReadString();
			Addressee = reader.ReadString();
			AddresseeInstanceId = reader.ReadString();
		}
	}
}
