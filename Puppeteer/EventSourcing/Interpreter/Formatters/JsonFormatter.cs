using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Puppeteer.EventSourcing.Interpreter.Formatters
{
	/// <summary>
	/// JSON byte-emission strategy. Preserves byte-for-byte the legacy
	/// hardcoded output of Output.cs (including the empty-document collapse
	/// "{}" → "", the EWI sidecar shape "EWI":[{...}], and the for-block
	/// rollback of empty iterations).
	///
	/// <para>
	/// State lives in instance fields. The framework pools JsonFormatter
	/// instances 1:1 with Output instances; <see cref="Reset"/> nulls all
	/// mutable state before the next Rent.
	/// </para>
	/// </summary>
	public sealed class JsonFormatter : IOutputFormatter
	{
		private StringBuilder sink;
		private bool needsComma;
		private bool inForIteration;
		private int contentStart;
		private Stack<CollectionLevel> levels;

		// A collection renders in place: its content is written into the sink
		// right after the content of its parent, and each level only remembers
		// where it began. Rolling back an empty collection truncates the sink to
		// that offset. The levels never copy the document, so the cost of
		// opening a collection does not grow with what was rendered before it.
		private readonly struct CollectionLevel
		{
			internal CollectionLevel(int headerStart, int parentContentStart, bool savedNeedsComma, bool savedInForIteration, bool headerWritten)
			{
				HeaderStart = headerStart;
				ParentContentStart = parentContentStart;
				SavedNeedsComma = savedNeedsComma;
				SavedInForIteration = savedInForIteration;
				HeaderWritten = headerWritten;
			}

			internal int HeaderStart { get; }
			internal int ParentContentStart { get; }
			internal bool SavedNeedsComma { get; }
			internal bool SavedInForIteration { get; }
			internal bool HeaderWritten { get; }
		}

		private const string FractionalFormat = "0.######################";
		private const string DateFormat = "MM/dd/yyyy";
		private const string DateTimeFormat = "MM/dd/yyyy HH:mm:ss";
		private const string GeneralDateTimeFormat = "M/d/yyyy h:mm:ss tt";


		// Every rendering below names InvariantCulture. The formats this sink emits
		// are defined by the framework, so they cannot be left to whichever culture
		// the host happens to run under -- and the previous arrangement, assigning a
		// named culture to DefaultThreadCurrent*Culture from a static constructor,
		// paid for that determinism twice over: it reached out of the framework to
		// re-decide the whole process's culture as a side effect of loading a type,
		// and it made the engine unable to start on a runtime built without
		// globalization data, where the named culture does not exist.

		// ── Pool lifecycle ─────────────────────────────────────────────────

		public string MediaType => "application/json";

		public IOutputFormatter CreateNew() => new JsonFormatter();

		public void Reset()
		{
			sink = null;
			needsComma = false;
			inForIteration = false;
			contentStart = 0;
			levels?.Clear();
		}

		public bool CollapseEmptyToString => true;

		public bool IsDocumentEmpty => sink != null && sink.Length == 1;

		// ── Document lifecycle ─────────────────────────────────────────────

		public void BeginDocument(StringBuilder sink)
		{
			this.sink = sink;
			contentStart = sink.Length;
			sink.Append('{');
			needsComma = false;
			inForIteration = false;
		}

		public void EndDocument()
		{
			sink.Append('}');
		}

		// ── Collection (for-block) ─────────────────────────────────────────

		public void BeginCollection()
		{
			OpenLevel(headerWritten: false, sink.Length);
		}

		public void BeginCollection(ReadOnlySpan<char> collectionName)
		{
			int headerStart = sink.Length;
			if (needsComma) sink.Append(',');
			sink.Append('"');
			WriteAlias(collectionName);
			sink.Append('"').Append(':').Append('[');
			OpenLevel(headerWritten: true, headerStart);
		}

		private void OpenLevel(bool headerWritten, int headerStart)
		{
			levels ??= new Stack<CollectionLevel>();
			levels.Push(new CollectionLevel(headerStart, contentStart, needsComma, inForIteration, headerWritten));

			contentStart = sink.Length;
			sink.Append('{');
			inForIteration = false;
			needsComma = false;
		}

		public void EndCollection(ReadOnlySpan<char> collectionName)
		{
			CollectionLevel level = levels.Pop();
			int innerLength = sink.Length - contentStart;

			if (innerLength <= 1)
			{
				// Empty for-block: nothing it wrote survives, header included.
				sink.Remove(level.HeaderStart, sink.Length - level.HeaderStart);
				needsComma = level.SavedNeedsComma;
			}
			else if (level.HeaderWritten)
			{
				sink.Append(']');
				needsComma = true;
			}
			else
			{
				// Opened without its name: the header goes in front of the
				// content, so the content moves once, through a pooled buffer.
				char[] inner = ArrayPool<char>.Shared.Rent(innerLength);
				try
				{
					sink.CopyTo(contentStart, inner, 0, innerLength);
					sink.Remove(level.HeaderStart, sink.Length - level.HeaderStart);
					needsComma = level.SavedNeedsComma;
					WritePair(collectionName, inner.AsSpan(0, innerLength));
				}
				finally
				{
					ArrayPool<char>.Shared.Return(inner);
				}
			}

			contentStart = level.ParentContentStart;
			inForIteration = level.SavedInForIteration;
		}

		public void BeginCollectionItem()
		{
			inForIteration = true;
			if (sink.Length - contentStart > 1)
			{
				sink.Append(',').Append('{');
			}
			needsComma = false;
		}

		public void EndCollectionItem()
		{
			if (sink.Length - contentStart > 1)
			{
				bool emptyIteration =
					sink[sink.Length - 2] == ',' &&
					sink[sink.Length - 1] == '{';
				if (emptyIteration)
				{
					sink.Remove(sink.Length - 2, 2);
				}
				else
				{
					sink.Append('}');
				}
			}
			inForIteration = false;
		}

		// ── Field (scalar) ─────────────────────────────────────────────────

		public void Field(ReadOnlySpan<char> name, bool value)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(name);
			sink.Append('"').Append(':').Append(value ? "true" : "false");
			needsComma = true;
		}

		public void Field(ReadOnlySpan<char> name, int value)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(name);
			sink.Append('"').Append(':');
			AppendInvariant(value);
			needsComma = true;
		}

		public void Field(ReadOnlySpan<char> name, long value)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(name);
			sink.Append('"').Append(':');
			AppendInvariant(value);
			needsComma = true;
		}

		public void Field(ReadOnlySpan<char> name, double value)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(name);
			sink.Append('"').Append(':');
			AppendFractional(value);
			needsComma = true;
		}

		public void Field(ReadOnlySpan<char> name, decimal value)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(name);
			sink.Append('"').Append(':');
			AppendFractional(value);
			needsComma = true;
		}

		public void Field(ReadOnlySpan<char> name, string value)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(name);
			sink.Append('"').Append(':');
			if (value == null)
			{
				sink.Append("null");
			}
			else
			{
				sink.Append('"');
				EscapeString(value);
				sink.Append('"');
			}
			needsComma = true;
		}

		public void Field(ReadOnlySpan<char> name, DateTime value)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(name);
			sink.Append('"').Append(':').Append('"');
			AppendDate(value);
			sink.Append('"');
			needsComma = true;
		}

		public void Field(ReadOnlySpan<char> name, char value)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			WriteAlias(name);
			sink.Append('"').Append(':').Append('"').Append(value).Append('"');
			needsComma = true;
		}

		// ── Field (collection of primitives) ───────────────────────────────

		public void Field(ReadOnlySpan<char> name, IEnumerable<int> values)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(name);
			sink.Append('"').Append(':').Append('[');
			bool needsCommaArr = false;
			foreach (var value in values)
			{
				if (needsCommaArr) sink.Append(',');
				AppendInvariant(value);
				needsCommaArr = true;
			}
			sink.Append(']');
			needsComma = true;
		}

		public void Field(ReadOnlySpan<char> name, IEnumerable<long> values)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(name);
			sink.Append('"').Append(':').Append('[');
			bool needsCommaArr = false;
			foreach (var value in values)
			{
				if (needsCommaArr) sink.Append(',');
				AppendInvariant(value);
				needsCommaArr = true;
			}
			sink.Append(']');
			needsComma = true;
		}

		public void Field(ReadOnlySpan<char> name, IEnumerable<double> values)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(name);
			sink.Append('"').Append(':').Append('[');
			bool needsCommaArr = false;
			foreach (var value in values)
			{
				if (needsCommaArr) sink.Append(',');
				AppendInvariant(value);
				needsCommaArr = true;
			}
			sink.Append(']');
			needsComma = true;
		}

		public void Field(ReadOnlySpan<char> name, IEnumerable<decimal> values)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(name);
			sink.Append('"').Append(':').Append('[');
			bool needsCommaArr = false;
			foreach (var value in values)
			{
				if (needsCommaArr) sink.Append(',');
				AppendInvariant(value);
				needsCommaArr = true;
			}
			sink.Append(']');
			needsComma = true;
		}

		public void Field(ReadOnlySpan<char> name, IEnumerable<string> values)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(name);
			sink.Append('"').Append(':').Append('[');
			bool needsCommaArr = false;
			foreach (var value in values)
			{
				if (needsCommaArr) sink.Append(',');
				sink.Append('"');
				EscapeString(value);
				sink.Append('"');
				needsCommaArr = true;
			}
			sink.Append(']');
			needsComma = true;
		}

		public void Field(ReadOnlySpan<char> name, IEnumerable<bool> values)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(name);
			sink.Append('"').Append(':').Append('[');
			bool needsCommaArr = false;
			foreach (var value in values)
			{
				if (needsCommaArr) sink.Append(',');
				sink.Append(value ? "true" : "false");
				needsCommaArr = true;
			}
			sink.Append(']');
			needsComma = true;
		}

		public void Field(ReadOnlySpan<char> name, IEnumerable<DateTime> values)
		{
			// Legacy behavior preserved byte-for-byte: in Output.cs:783-816
			// the per-element body appends BOTH a formatted-string AND the
			// raw DateTime value (via the implicit StringBuilder.Append(object)
			// overload that calls value.ToString()). That double-emit is a
			// long-standing quirk that some tests may depend on; do not
			// "fix" without first verifying every snapshot test.
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(name);
			sink.Append('"').Append(':').Append('[');
			bool needsCommaArr = false;
			foreach (var value in values)
			{
				if (needsCommaArr) sink.Append(',');
				sink.Append('"');
				AppendDate(value);
				// Same bytes as before, now named: this second copy used to render
				// through the ambient culture the engine pinned process-wide.
				AppendInvariant(value, GeneralDateTimeFormat);
				sink.Append('"');
				needsCommaArr = true;
			}
			sink.Append(']');
			needsComma = true;
		}

		public void Field(ReadOnlySpan<char> name, IEnumerable<object> values)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(name);
			sink.Append('"').Append(':').Append('[');
			bool needsCommaArr = false;
			foreach (var value in values)
			{
				if (needsCommaArr) sink.Append(',');
				if (value is int intValue)
				{
					AppendInvariant(intValue);
				}
				else if (value is double doubleValue)
				{
					AppendInvariant(doubleValue);
				}
				else if (value is decimal decimalValue)
				{
					AppendInvariant(decimalValue);
				}
				else if (value is string stringValue)
				{
					sink.Append('"');
					EscapeString(stringValue);
					sink.Append('"');
				}
				else if (value is DateTime dateTimeValue)
				{
					AppendDate(dateTimeValue);
				}
				else if (value is bool boolValue)
				{
					sink.Append(boolValue ? "true" : "false");
				}
				else
				{
					// A sequence of unknown element type: each element is decided
					// here, on its runtime type. A leaf without a branch of its own
					// (long, char, an enum) renders as itself; material does not
					// render at all -- the sink emits values, and a rendering of the
					// material would be the material authoring the projection.
					Type elementType = value.GetType();
					if (!ProjectionLeaf.IsLeaf(elementType)) throw ProjectionLeaf.MaterialReachedTheSink(elementType);
					sink.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
				}
				needsCommaArr = true;
			}
			sink.Append(']');
			needsComma = true;
		}

		// ── Field (fallback runtime-dispatch) ──────────────────────────────

		public void Field(ReadOnlySpan<char> name, object values)
		{
			if (values == null)
			{
				Field(name, (string)null);
				return;
			}

			var type = values.GetType();
			if (type == typeof(int))
			{
				Field(name, (int)values);
			}
			else if (type == typeof(string))
			{
				Field(name, (string)values);
			}
			else if (type == typeof(double))
			{
				Field(name, (double)values);
			}
			else if (type == typeof(decimal))
			{
				Field(name, (decimal)values);
			}
			else if (type == typeof(DateTime))
			{
				Field(name, (DateTime)values);
			}
			else if (type == typeof(bool))
			{
				Field(name, (bool)values);
			}
			else if (type.IsEnum)
			{
				Field(name, values.ToString());
			}
			else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
			{
				Type elementType = type.GetGenericArguments()[0];
				if (elementType == typeof(int))
				{
					Field(name, (IEnumerable<int>)values);
				}
				else if (elementType == typeof(string))
				{
					Field(name, (IEnumerable<string>)values);
				}
				else if (elementType == typeof(double))
				{
					Field(name, (IEnumerable<double>)values);
				}
				else if (elementType == typeof(DateTime))
				{
					Field(name, (IEnumerable<DateTime>)values);
				}
				else if (elementType == typeof(bool))
				{
					Field(name, (IEnumerable<bool>)values);
				}
				else
				{
					Field(name, (IEnumerable<object>)values);
				}
			}
			else if (type.IsArray)
			{
				Type elementType = type.GetElementType();
				if (elementType == typeof(int))
				{
					Field(name, (IEnumerable<int>)values);
				}
				else if (elementType == typeof(string))
				{
					Field(name, (IEnumerable<string>)values);
				}
				else if (elementType == typeof(double))
				{
					Field(name, (IEnumerable<double>)values);
				}
				else if (elementType == typeof(DateTime))
				{
					Field(name, (IEnumerable<DateTime>)values);
				}
				else if (elementType == typeof(bool))
				{
					Field(name, (IEnumerable<bool>)values);
				}
				else
				{
					Field(name, (IEnumerable<object>)values);
				}
			}
			else
			{
				// The static pass could not decide this value's type, so the refusal
				// lands here instead: the sink emits values, never material. A leaf
				// without a branch of its own (long, char) renders as itself.
				if (!ProjectionLeaf.IsLeaf(type)) throw ProjectionLeaf.MaterialReachedTheSink(type);
				WritePairExp(name, values);
			}
		}

		// ── EWIs ───────────────────────────────────────────────────────────

		public void BeginEwis()
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			WriteAlias("EWI");
			sink.Append('"').Append(':').Append('[');
			needsComma = false;
		}

		public void Ewi(string type, string value)
		{
			if (needsComma) sink.Append(',');
			sink.Append('{').Append('"');
			WriteAlias(type);
			sink.Append('"').Append(':').Append('"');
			EscapeString(value);
			sink.Append('"').Append('}');
			needsComma = true;
		}

		public void EndEwis()
		{
			sink.Append(']');
			needsComma = true;
		}

		// ── Raw splice (JSON-only escape hatch for V1 EvalStatement) ───────

		public void RawSplice(string stream, int startIndex, int count)
		{
			if (needsComma) sink.Append(',');
			sink.Append(stream, startIndex, count);
			needsComma = true;
		}

		// ── Private helpers ────────────────────────────────────────────────

		// EscapeString rewrites the quote, the backslash and every char for which
		// char.IsControl holds (U+0000-U+001F and U+007F-U+009F). The runs between
		// them are appended as one span each. The scan is scalar on purpose: the
		// names and values a document carries are short, and a vectorized search
		// over a set with non-ASCII members costs more to set up than it saves.
		private void EscapeString(ReadOnlySpan<char> value)
		{
			int runStart = 0;
			for (int i = 0; i < value.Length; i++)
			{
				char c = value[i];
				if (c >= ' ' && c != '"' && c != '\\' && (c < '\u007F' || c > '\u009F')) continue;
				if (i > runStart) sink.Append(value.Slice(runStart, i - runStart));
				AppendEscaped(c);
				runStart = i + 1;
			}
			if (runStart < value.Length) sink.Append(value.Slice(runStart));
		}

		private void AppendEscaped(char c)
		{
			switch (c)
			{
				case '\\':
					sink.Append('\\');
					sink.Append('\\');
					break;
				case '"':
					sink.Append('\\');
					sink.Append('"');
					break;
				case '\b':
					sink.Append("\\b");
					break;
				case '\f':
					sink.Append("\\f");
					break;
				case '\n':
					sink.Append("\\n");
					break;
				case '\r':
					sink.Append("\\r");
					break;
				case '\t':
					sink.Append("\\t");
					break;
				default:
					sink.Append("\\u");
					AppendInvariant((int)c, "x4");
					break;
			}
		}

		private void WriteAlias(ReadOnlySpan<char> alias)
		{
			int runStart = 0;
			for (int i = 0; i < alias.Length; i++)
			{
				char c = alias[i];
				if (c != '"' && c != '\\') continue;
				if (i > runStart) sink.Append(alias.Slice(runStart, i - runStart));
				sink.Append('\\').Append(c);
				runStart = i + 1;
			}
			if (runStart < alias.Length) sink.Append(alias.Slice(runStart));
		}

		// The renderings below format into a stack buffer and append the span,
		// so a leaf costs no intermediate string. A value whose rendering does
		// not fit the buffer falls back to ToString with the same format.
		private void AppendInvariant<T>(T value, string format = null) where T : struct, ISpanFormattable
		{
			Span<char> buffer = stackalloc char[32];
			if (value.TryFormat(buffer, out int written, format, CultureInfo.InvariantCulture))
			{
				sink.Append(buffer.Slice(0, written));
			}
			else
			{
				sink.Append(value.ToString(format, CultureInfo.InvariantCulture));
			}
		}

		private void AppendFractional<T>(T value) where T : struct, ISpanFormattable
		{
			Span<char> buffer = stackalloc char[64];
			ReadOnlySpan<char> text = value.TryFormat(buffer, out int written, FractionalFormat, CultureInfo.InvariantCulture)
				? buffer.Slice(0, written)
				: value.ToString(FractionalFormat, CultureInfo.InvariantCulture);
			sink.Append(text);
			if (text.IndexOf('.') == -1) sink.Append(".0");
		}

		private void AppendDate(DateTime value)
		{
			bool midnight = value.Hour == 0 && value.Minute == 0 && value.Second == 0;
			AppendInvariant(value, midnight ? DateFormat : DateTimeFormat);
		}

		private void WritePair(ReadOnlySpan<char> alias, ReadOnlySpan<char> text)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			WriteAlias(alias);
			sink.Append('"').Append(':').Append('[');
			sink.Append(text);
			sink.Append(']');
			needsComma = true;
		}

		private void WritePairExp(ReadOnlySpan<char> alias, object value)
		{
			if (needsComma) sink.Append(',');
			sink.Append('"');
			EscapeString(alias);
			sink.Append('"').Append(':');
			sink.Append(Convert.ToString(value, CultureInfo.InvariantCulture));
			needsComma = true;
		}
	}
}
