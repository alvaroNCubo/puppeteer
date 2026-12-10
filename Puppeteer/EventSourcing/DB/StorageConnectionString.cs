using System;
using System.Collections.Generic;
using System.Text;

namespace Puppeteer.EventSourcing.DB
{
	// Engine-level settings a connection string may carry that NO backend knows how
	// to parse. They are stripped before the string reaches a backend, because a
	// strict ADO.NET builder refuses an unknown option while parsing -- before any
	// I/O -- so leaving one in would abort at boot rather than be ignored.
	//
	// Returned as a value rather than a tuple so that adding a setting does not
	// change the shape of every call site: the set of engine-level keys grows, and
	// each consumer reads only the ones it is responsible for.
	internal readonly struct StorageOptions
	{
		// The string as a backend must receive it: every engine-level key removed.
		internal string SanitizedConnectionString { get; }

		// Absent (null) when the journal is not buffered locally.
		internal string LocalBufferPath { get; }

		// Whether this actor records the runtime's verdict on verbs that misfired.
		// Opt-in, and opt-in HERE rather than through an API call, so that it can be
		// turned on for an actor whose host code cannot be changed and for entry
		// paths that never build a fluent invocation -- replay included.
		internal bool MisfirePlaneEnabled { get; }

		internal StorageOptions(string sanitizedConnectionString, string localBufferPath, bool misfirePlaneEnabled)
		{
			SanitizedConnectionString = sanitizedConnectionString;
			LocalBufferPath = localBufferPath;
			MisfirePlaneEnabled = misfirePlaneEnabled;
		}
	}

	// Backend-orthogonal pre-parser: extracts the engine-level keys from any
	// connection string (FS / MySQL / SQLServer / IN_MEMORY) and returns the
	// sanitized connection string plus the settings they carried. Every consumer of
	// the storage configuration must run this before handing the string to a
	// backend; skipping it makes two engine features mutually exclusive on the
	// backends whose driver validates keys.
	internal static class StorageConnectionString
	{
		internal const string LocalBufferPathKey = "localBufferPath";
		internal const string MisfiresKey = "misfires";

		internal static StorageOptions Extract(string connectionString)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(connectionString);

			if (!connectionString.Contains('='))
				return new StorageOptions(connectionString, null, false);

			string localBufferPath = null;
			bool bufferKeySeen = false;
			bool misfirePlaneEnabled = false;
			bool misfiresKeySeen = false;
			var kept = new List<string>();

			foreach (string segment in connectionString.Split(';'))
			{
				if (string.IsNullOrWhiteSpace(segment))
				{
					kept.Add(segment);
					continue;
				}

				int eq = segment.IndexOf('=');
				if (eq < 0)
				{
					kept.Add(segment);
					continue;
				}

				string key = segment[..eq].Trim();
				string value = segment[(eq + 1)..].Trim();

				if (key.Equals(LocalBufferPathKey, StringComparison.OrdinalIgnoreCase))
				{
					if (bufferKeySeen)
						throw new ArgumentException($"Connection string contains '{LocalBufferPathKey}' more than once. Provide it at most once.", nameof(connectionString));
					if (string.IsNullOrWhiteSpace(value))
						throw new ArgumentException($"Connection string key '{LocalBufferPathKey}' is present but has no value. Either remove the key (no buffer) or set it to a writable absolute path.", nameof(connectionString));

					localBufferPath = value;
					bufferKeySeen = true;
					continue;
				}

				if (key.Equals(MisfiresKey, StringComparison.OrdinalIgnoreCase))
				{
					if (misfiresKeySeen)
						throw new ArgumentException($"Connection string contains '{MisfiresKey}' more than once. Provide it at most once.", nameof(connectionString));

					misfirePlaneEnabled = ParseMisfiresValue(value);
					misfiresKeySeen = true;
					continue;
				}

				kept.Add(segment);
			}

			var sanitized = new StringBuilder();
			for (int i = 0; i < kept.Count; i++)
			{
				if (i > 0) sanitized.Append(';');
				sanitized.Append(kept[i]);
			}

			return new StorageOptions(sanitized.ToString(), localBufferPath, misfirePlaneEnabled);
		}

		// Refused rather than defaulted: a value the engine does not recognize means
		// the operator asked for something, and silently reading it as "off" would
		// leave an actor without the plane its configuration says it has.
		private static bool ParseMisfiresValue(string value)
		{
			if (value.Equals("on", StringComparison.OrdinalIgnoreCase)
				|| value.Equals("true", StringComparison.OrdinalIgnoreCase)
				|| value.Equals("1", StringComparison.Ordinal))
				return true;

			if (value.Equals("off", StringComparison.OrdinalIgnoreCase)
				|| value.Equals("false", StringComparison.OrdinalIgnoreCase)
				|| value.Equals("0", StringComparison.Ordinal))
				return false;

			throw new ArgumentException(
				$"Connection string key '{MisfiresKey}' has the unrecognized value '{value}'. Use on/off (true/false, 1/0), or remove the key.",
				nameof(value));
		}
	}
}
