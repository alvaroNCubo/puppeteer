using System;
using System.Collections.Generic;
using System.Reflection;

namespace Puppeteer
{
	public class ActorV2 : Actor
	{
		// Every Perform* that failed with an exception, once per call: what the host is told
		// about the call (a LanguageError or a DomainError) and the exception itself, which
		// still reaches the caller unwrapped. A refused check is not a failure and does not
		// raise it; neither does an actor that stopped serving (its stop is reported once,
		// by the stop itself).
		//
		// Raised on the caller's thread before the exception reaches it. An observer that
		// throws is logged and does not replace the original exception.
		public event Action<PerformError, Exception> ExecutionFailed;

		// The runtime's verdict on a verb that WAS enacted and then failed, keyed by the
		// journal EntryId it occupies. Distinct from ExecutionFailed, which also fires for
		// queries and for calls that died while preparing -- those never became acts, hold
		// no entry id, and so cannot be keyed to anything.
		//
		// Raised outside the actor's exclusive section, and before the original exception
		// reaches the caller. It does not relieve the caller of answering the failed
		// request: the exception is still the answer. This is for the reader who comes
		// later and asks what happened at a given entry.
		public event Action<Misfire> MisfireObserved
		{
			add { Handler.MisfireObserved += value; }
			remove { Handler.MisfireObserved -= value; }
		}

		public ActorV2(string name) : base(name)
		{
		}

		public ActorV2(string name, params Assembly[] libraryAssemblies)
			: base(name, libraryAssemblies)
		{
		}

		public ActorV2(ActorV1 actor) : base(actor)
		{
		}

		// The one place a failed perform is reported, whichever surface ran it (a fluent
		// invocation, or a Performance's script entry points): builds the host's view of
		// the call, leaves it on the exception for the host's exception handling, and
		// tells the observers. An actor that stopped serving already reported its stop
		// (log, console, metric) and every request queued behind it receives the same
		// refusal, so it is not reported again per call.
		//
		// parameters and playbillValues are rendered to text here, so they may be pooled
		// instances that return to the pool right after; either may be null when the call
		// carried none.
		internal void ReportFailure(Exception failure, string checkScript, string script, bool isQuery,
			Parameters parameters, Parameters playbillValues)
		{
			ArgumentNullException.ThrowIfNull(failure);
			ArgumentNullException.ThrowIfNull(checkScript);
			ArgumentNullException.ThrowIfNull(script);

			if (failure is ActorStoppedException) return;

			PerformError error = PerformError.Classify(failure, Name, checkScript, script, isQuery,
				DescribeValues(parameters), DescribeValues(playbillValues));
			PerformError.Attach(failure, error);
			RaiseExecutionFailed(error, failure);
		}

		// Rendering the values must not replace the failure being reported.
		private string DescribeValues(Parameters values)
		{
			if (values == null) return string.Empty;
			try
			{
				return values.SerializeForTransport(Handler.JournalDatabaseType);
			}
			catch (Exception renderFailure)
			{
				Handler.Logger.Error($"Could not render the values of a failed perform on actor '{Name}'.", renderFailure);
				return string.Empty;
			}
		}

		private void RaiseExecutionFailed(PerformError error, Exception failure)
		{
			ArgumentNullException.ThrowIfNull(error);
			ArgumentNullException.ThrowIfNull(failure);

			Action<PerformError, Exception> observers = ExecutionFailed;
			if (observers == null) return;

			try
			{
				observers(error, failure);
			}
			catch (Exception observerFailure)
			{
				Handler.Logger.Error($"An ExecutionFailed observer of actor '{Name}' threw. The failure it observed still reaches the caller.", observerFailure);
			}
		}

		// True when this actor's storage was configured with the misfire plane on
		// (misfires=on in the connection string). Off, MisfireObserved still fires;
		// what the plane adds is that the verdict outlives the process.
		public bool MisfirePlaneEnabled => Handler.MisfirePlaneEnabled;

		// Why this actor's replay stopped, when it did: configuring storage over a journal
		// whose re-execution contradicts the record throws, and the reason -- the entry
		// and the two verdicts -- stays readable here. False while nothing was suspended.
		public bool TryGetReplaySuspension(out ReplaySuspension suspension)
		{
			return Handler.TryGetReplaySuspension(out suspension);
		}

		// The verdict held for one journal entry, if the plane holds one. False for an
		// entry that succeeded, for an entry whose verdict was never recorded, and for
		// every entry when the plane is off.
		public bool TryReadMisfire(long entryId, out Misfire misfire)
		{
			return Handler.TryReadMisfire(entryId, out misfire);
		}

		// Verdicts for entries after the given id, appended in ascending EntryId
		// order. Empty when the plane is off.
		public void ReadMisfiresAfter(long afterEntryId, List<Misfire> result)
		{
			ArgumentNullException.ThrowIfNull(result);

			Handler.ReadMisfiresAfter(afterEntryId, result);
		}

		public ActorV2Invocation Using(string scriptForChk, string scriptForCmd)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(scriptForChk);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(scriptForCmd);

			return new ActorV2Invocation(this, scriptForChk, scriptForCmd);
		}

		public ActorV2Invocation Using(string script)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(script);

			return new ActorV2Invocation(this, script);
		}

		public RentedParameter RentedParameters()
		{
			var parameters = Handler.ParametersPool.Rent();
			return new RentedParameter(this, parameters);
		}
	}

	public sealed class RentedParameter : IDisposable
	{
		internal readonly ActorV2 Actor;
		private bool _disposed = false;

		internal Parameters Parameters { get; }

		internal RentedParameter(ActorV2 actor, Parameters parameters)
		{
			Actor = actor ?? throw new ArgumentNullException(nameof(actor));
			Parameters = parameters ?? throw new ArgumentNullException(nameof(parameters));
		}

		public Parameter this[string parameterName]
		{
			get
			{
				return Parameters[parameterName];
			}
		}

		public void Dispose()
		{
			if (!_disposed)
			{
				Actor.Handler.ParametersPool.Return(Parameters);
				_disposed = true;
			}
		}
	}



}
