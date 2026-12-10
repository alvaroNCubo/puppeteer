using Puppeteer.EventSourcing.Follower;
using System;
using System.Linq.Expressions;
using System.Text;

namespace Puppeteer.EventSourcing.Interpreter.Libraries
{
	class LiteralString : AstExpression
	{
		internal const Char SLASH_OR_SINGLE_QUOTED_CHARACTER = '\u0000'; //For SQLServer it is SINGLE_QUOTED && MySQL is SLASH
		internal const Char DOUBLE_QUOTED_CHARACTER = '\u0001';
		internal const Char PIPE_CHARACTER = '\u0002';
		internal readonly static LiteralString EMPTY = new LiteralString("");

		private readonly string value;

		// The literal text itself, for a caller that must decide how to RENDER it
		// rather than what it evaluates to -- a name position writes it bare.
		internal string Value => value;

		internal LiteralString(string value)
		{
			this.value = value;
		}

		internal override Type ComputeType()
		{
			return typeof(string);
		}

		internal override object Execute()
		{
			return value;
		}

		internal override Expression ExecuteExpression(ParameterExpression parametersParam)
		{
			return Expression.Constant(this.value);
		}

		internal override void PreparePatternMatching(PatternListNode patternAst, ref int position)
		{
			patternAst.RegisterLiteral(value, ComputeType(), position);
		}

		internal override void write(StringBuilder output, DatabaseType databaseType)
		{
			Write(output, value, databaseType);
		}

		internal static void Write(StringBuilder output, string value, DatabaseType databaseType)
		{
			// One canonical encoding for every backend: \' and \\ are the only escape
			// sequences inside a '...' literal, both for the Lexer/Parser (script text)
			// and for Parameters.LoadArguments (argument blobs). The backslash MUST be
			// escaped too, otherwise the encoding is not invertible: a value ending in \
			// would be written as \' (an escaped quote, so the literal never closes) and a
			// value holding \\ would read back as a single \. The readers decode exactly
			// these two sequences, so write -> read is the identity on any string.
			if (value == null) throw new ArgumentNullException(nameof(value));

			if (databaseType == DatabaseType.MySQL || databaseType == DatabaseType.SQLServer
				|| databaseType == DatabaseType.IN_MEMORY || databaseType == DatabaseType.FileSystem || databaseType == DatabaseType.PlainText)
			{
				output.Append('\'');
				foreach (char c in value)
				{
					switch (c)
					{
						case '\'':
							output.Append('\\').Append('\'');
							break;
						case '\\':
							output.Append('\\').Append('\\');
							break;
						default:
							output.Append(c);
							break;
					}
				}
				output.Append('\'');
			}
		}

		internal override void Visit(ASTVisitor v)
		{
			if (this.GetType() == v.Target)
			{
				v.OnVisit(this);
			}
		}

	}

}
