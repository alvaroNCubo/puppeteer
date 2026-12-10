using System;

namespace Puppeteer.EventSourcing.Follower
{
	// Tells a fault that indicts the Reaction's DEFINITION from one raised by the entry being
	// processed. A definition fault (a $-capture with no journaled value to bind, an Action
	// declaration that cannot be read back, a Where or other program that cannot be resolved
	// or built) reproduces on every entry the Reaction meets, so no policy may continue past
	// it: continuing would apply the same fault to the whole journal. An entry fault depends
	// on what that entry carries.
	//
	// The mark travels on Exception.Data, so the exception keeps the type and message its
	// callers already rely on.
	internal static class ReactionDefinitionFault
	{
		private const string MarkKey = "Puppeteer.ReactionDefinitionFault";

		internal static TException Mark<TException>(TException exception) where TException : Exception
		{
			ArgumentNullException.ThrowIfNull(exception);

			exception.Data[MarkKey] = true;
			return exception;
		}

		internal static bool Is(Exception exception)
		{
			ArgumentNullException.ThrowIfNull(exception);

			for (Exception current = exception; current != null; current = current.InnerException)
			{
				if (current is PatternCaptureException) return true;
				if (current.Data.Contains(MarkKey)) return true;
			}
			return false;
		}
	}
}
