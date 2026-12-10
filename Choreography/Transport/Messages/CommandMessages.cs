using System;
using System.IO;
using System.Text;
using Choreography.StageManager;

namespace Choreography.Transport
{
    public enum ForwardCommandType : byte
    {
        Script = 0,
        Action = 1,
        CheckThenCommand = 2
    }

    public sealed class ForwardCommand : StageManagerMessage
    {
        public override StageManagerMessageType MessageType => StageManagerMessageType.ForwardCommand;

        public Guid CommandId { get; private set; }
        public ForwardCommandType CommandType { get; private set; }
        public string Script { get; private set; }
        public string SerializedParameters { get; private set; }
        public DateTime OccurredAt { get; private set; }
        public string Ip { get; private set; }
        public string User { get; private set; }
        public int ActionId { get; private set; }
        public string CheckScript { get; private set; }

        public ForwardCommand(PerformerId senderId, Guid commandId, string script, string serializedParameters,
            DateTime occurredAt, string ip, string user)
            : base(senderId)
        {
            if (script == null) throw new ArgumentNullException(nameof(script));
            CommandId = commandId;
            CommandType = ForwardCommandType.Script;
            Script = script;
            SerializedParameters = serializedParameters ?? string.Empty;
            OccurredAt = occurredAt;
            Ip = ip ?? string.Empty;
            User = user ?? string.Empty;
            ActionId = 0;
        }

        public ForwardCommand(PerformerId senderId, Guid commandId, int actionId, string arguments, string serializedParameters,
            DateTime occurredAt, string ip, string user)
            : base(senderId)
        {
            CommandId = commandId;
            CommandType = ForwardCommandType.Action;
            Script = arguments ?? string.Empty;
            SerializedParameters = serializedParameters ?? string.Empty;
            OccurredAt = occurredAt;
            Ip = ip ?? string.Empty;
            User = user ?? string.Empty;
            ActionId = actionId;
        }

        public ForwardCommand(PerformerId senderId, Guid commandId, string checkScript, string commandScript,
            string serializedParameters, DateTime occurredAt, string ip, string user)
            : base(senderId)
        {
            if (checkScript == null) throw new ArgumentNullException(nameof(checkScript));
            if (commandScript == null) throw new ArgumentNullException(nameof(commandScript));
            CommandId = commandId;
            CommandType = ForwardCommandType.CheckThenCommand;
            Script = commandScript;
            CheckScript = checkScript;
            SerializedParameters = serializedParameters ?? string.Empty;
            OccurredAt = occurredAt;
            Ip = ip ?? string.Empty;
            User = user ?? string.Empty;
            ActionId = 0;
        }

        internal ForwardCommand(PerformerId senderId, DateTime ts) : base(senderId, ts) { }

        protected override void WritePayload(BinaryWriter writer)
        {
            writer.Write(CommandId.ToByteArray());
            writer.Write((byte)CommandType);

            byte[] scriptBytes = Encoding.UTF8.GetBytes(Script);
            writer.Write(scriptBytes.Length);
            writer.Write(scriptBytes);

            byte[] paramsBytes = Encoding.UTF8.GetBytes(SerializedParameters);
            writer.Write(paramsBytes.Length);
            writer.Write(paramsBytes);

            writer.Write(OccurredAt.ToBinary());

            byte[] ipBytes = Encoding.UTF8.GetBytes(Ip);
            writer.Write(ipBytes.Length);
            writer.Write(ipBytes);

            byte[] userBytes = Encoding.UTF8.GetBytes(User);
            writer.Write(userBytes.Length);
            writer.Write(userBytes);

            writer.Write(ActionId);

            if (CommandType == ForwardCommandType.CheckThenCommand)
            {
                byte[] checkScriptBytes = Encoding.UTF8.GetBytes(CheckScript);
                writer.Write(checkScriptBytes.Length);
                writer.Write(checkScriptBytes);
            }
        }

        protected override void ReadPayload(BinaryReader reader)
        {
            CommandId = new Guid(reader.ReadBytes(16));
            CommandType = (ForwardCommandType)reader.ReadByte();

            int scriptLen = reader.ReadInt32();
            Script = Encoding.UTF8.GetString(reader.ReadBytes(scriptLen));

            int paramsLen = reader.ReadInt32();
            SerializedParameters = Encoding.UTF8.GetString(reader.ReadBytes(paramsLen));

            OccurredAt = DateTime.FromBinary(reader.ReadInt64());

            int ipLen = reader.ReadInt32();
            Ip = Encoding.UTF8.GetString(reader.ReadBytes(ipLen));

            int userLen = reader.ReadInt32();
            User = Encoding.UTF8.GetString(reader.ReadBytes(userLen));

            ActionId = reader.ReadInt32();

            if (CommandType == ForwardCommandType.CheckThenCommand)
            {
                int checkScriptLen = reader.ReadInt32();
                CheckScript = Encoding.UTF8.GetString(reader.ReadBytes(checkScriptLen));
            }
            else
            {
                CheckScript = string.Empty;
            }
        }
    }

    public sealed class CommandResult : StageManagerMessage
    {
        public override StageManagerMessageType MessageType => StageManagerMessageType.CommandResult;

        public Guid CommandId { get; private set; }
        public string Result { get; private set; }
        public bool Success { get; private set; }

        // The values the command left in the caller's Out and InOut slots, in the transport
        // form of Parameters (empty when the command declared none). The Director executes a
        // forwarded command on a Parameters rebuilt from the wire, so without this field the
        // Cast's caller never sees them.
        //
        // HasOutputs tells "the Director returned its outputs" apart from "the Director
        // predates this field". The field is appended at the END of the payload, so a member
        // that predates it reads the rest of the message unchanged and ignores the trailing
        // bytes, and a newer member reading an older reply finds no field (see
        // StageManagerMessage.HasMorePayload) instead of misreading the next bytes. The Cast
        // then refuses to report a default as the result (see StageManager.ForwardToDirector).
        public bool HasOutputs { get; private set; }
        public string Outputs { get; private set; } = string.Empty;

        public CommandResult(PerformerId senderId, Guid commandId, string result, bool success)
            : base(senderId)
        {
            CommandId = commandId;
            Result = result ?? string.Empty;
            Success = success;
        }

        public CommandResult(PerformerId senderId, Guid commandId, string result, bool success, string outputs)
            : this(senderId, commandId, result, success)
        {
            if (outputs == null) throw new ArgumentNullException(nameof(outputs));
            HasOutputs = true;
            Outputs = outputs;
        }

        internal CommandResult(PerformerId senderId, DateTime ts) : base(senderId, ts) { }

        protected override void WritePayload(BinaryWriter writer)
        {
            writer.Write(CommandId.ToByteArray());

            byte[] resultBytes = Encoding.UTF8.GetBytes(Result);
            writer.Write(resultBytes.Length);
            writer.Write(resultBytes);

            writer.Write(Success);

            if (HasOutputs)
            {
                byte[] outputsBytes = Encoding.UTF8.GetBytes(Outputs);
                writer.Write(outputsBytes.Length);
                writer.Write(outputsBytes);
            }
        }

        protected override void ReadPayload(BinaryReader reader)
        {
            CommandId = new Guid(reader.ReadBytes(16));

            int resultLen = reader.ReadInt32();
            Result = Encoding.UTF8.GetString(reader.ReadBytes(resultLen));

            Success = reader.ReadBoolean();

            if (HasMorePayload(reader))
            {
                int outputsLen = reader.ReadInt32();
                Outputs = Encoding.UTF8.GetString(reader.ReadBytes(outputsLen));
                HasOutputs = true;
            }
        }
    }
}
