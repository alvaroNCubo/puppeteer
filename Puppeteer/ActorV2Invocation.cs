using System;
using Puppeteer.EventSourcing.Playbill;

namespace Puppeteer
{
	public readonly ref struct ActorV2Invocation
	{
		private readonly ActorV2 _actor;
		private readonly string _scriptForChk;
		private readonly string _script;
		private readonly Parameters _parameters;
		private readonly bool _parametersAutoRented;
		// True when _parameters comes from a Rent BY SHAPE (key = _script):
		// WithParameters(configure) or the auto-rent of the Perform*. False for the
		// external RentedParameter lease, which is rented/returned keyless. Governs
		// whether the Return goes to the keyed pool or the keyless one.
		private readonly bool _parametersKeyed;

		// Playbill context — null when the invocation has no playbill attached
		// (typical for perf.Actor.Using(...) legacy path or for Performances that
		// never called .Playbill(...)). Constructed via Performance.Using(...) for
		// the Playbill-aware path.
		private readonly Playbill _playbill;
		private readonly string _playbillSchemaName;
		private readonly Parameters _playbillValues;

		// Non-null only on the WithParameters(Parameters source) path: the caller's own
		// instance, into which Out/InOut results are copied back after Perform. That
		// overload runs against a pool-rented COPY of source, so without this the computed
		// Out values would stay in the copy (returned to the pool) and never reach the
		// caller. Null for every other path (configure-lambda, RentedParameter lease,
		// auto-rent), whose parameters instance is either the caller's own or transient.
		private readonly Parameters _writeBackTarget;

		internal ActorV2Invocation(ActorV2 actor, string script)
		{
			_actor = actor;
			_scriptForChk = null;
			_script = script;
			_parameters = null;
			_parametersAutoRented = false;
			_parametersKeyed = false;
			_playbill = null;
			_playbillSchemaName = null;
			_playbillValues = null;
			_writeBackTarget = null;
		}

		internal ActorV2Invocation(ActorV2 actor, string scriptForChk, string script)
		{
			_actor = actor;
			_scriptForChk = scriptForChk;
			_script = script;
			_parameters = null;
			_parametersAutoRented = false;
			_parametersKeyed = false;
			_playbill = null;
			_playbillSchemaName = null;
			_playbillValues = null;
			_writeBackTarget = null;
		}

		// Playbill-aware constructors — used by Performance.Using(...) to attach
		// the Playbill context. The Performance is responsible for ensuring the
		// schemaName is registered in the Playbill before construction.
		internal ActorV2Invocation(ActorV2 actor, string script, Playbill playbill, string playbillSchemaName)
		{
			_actor = actor;
			_scriptForChk = null;
			_script = script;
			_parameters = null;
			_parametersAutoRented = false;
			_parametersKeyed = false;
			_playbill = playbill;
			_playbillSchemaName = playbillSchemaName;
			_playbillValues = null;
			_writeBackTarget = null;
		}

		internal ActorV2Invocation(ActorV2 actor, string scriptForChk, string script, Playbill playbill, string playbillSchemaName)
		{
			_actor = actor;
			_scriptForChk = scriptForChk;
			_script = script;
			_parameters = null;
			_parametersAutoRented = false;
			_parametersKeyed = false;
			_playbill = playbill;
			_playbillSchemaName = playbillSchemaName;
			_playbillValues = null;
			_writeBackTarget = null;
		}

		private ActorV2Invocation(ActorV2 actor, string scriptForChk, string script,
			Parameters parameters, bool parametersAutoRented, bool parametersKeyed,
			Playbill playbill, string playbillSchemaName, Parameters playbillValues,
			Parameters writeBackTarget = null)
		{
			_actor = actor;
			_scriptForChk = scriptForChk;
			_script = script;
			_parameters = parameters;
			_parametersAutoRented = parametersAutoRented;
			_parametersKeyed = parametersKeyed;
			_playbill = playbill;
			_playbillSchemaName = playbillSchemaName;
			_playbillValues = playbillValues;
			_writeBackTarget = writeBackTarget;
		}

		public ActorV2Invocation WithParameters(Action<Parameters> configure)
		{
			ArgumentNullException.ThrowIfNull(configure);

			// Rent BY SHAPE with key = _script: the rented instance keeps the slots of its
			// previous caller and configure only overwrites values. One text may be
			// performed by callers that bind different lists, so the slots this configure
			// does not bind are dropped (EndBinding) instead of carrying another caller's
			// values into this call and its journal entry.
			var parameters = _actor.Handler.ParametersPool.Rent(_script);
			configure(parameters);
			parameters.EndBinding();

			return new ActorV2Invocation(_actor, _scriptForChk, _script, parameters, parametersAutoRented: false, parametersKeyed: true,
				_playbill, _playbillSchemaName, _playbillValues);
		}

		// Bind a caller-supplied set of values into this command, reusing the pool. The
		// source holds the values; this copies value by value into the rented set — no new
		// allocation beyond the pooled instance, and no parameter declarations re-derived
		// from the script.
		//
		// The copy is BY NAME, so the source's parameter names must be the ones the script
		// references. A received tell's payload does NOT satisfy that: it is positional and
		// carries no names of its own (the hearer owns the signature). To apply a carried
		// payload, declare the hearer's own signature and load the ordered values into it
		// first — the round-trip ToldMapping.BuildValues performs — then pass THAT set here.
		//
		// source is also retained as the write-back target: because the operation runs
		// against the pooled COPY, any Out/InOut result computed by the script would
		// otherwise die with the copy when it returns to the pool. After Perform the
		// Perform* methods copy those results back into source (see WriteBackOutputsFrom),
		// so `p[name].GetValue()` on the caller's own instance observes the computed value.
		public ActorV2Invocation WithParameters(Parameters source)
		{
			ArgumentNullException.ThrowIfNull(source);

			var parameters = _actor.Handler.ParametersPool.Rent(_script);
			foreach (var p in source)
			{
				// Preserve the parameter MODIFIER (In/Out/InOut), not just the value. An Out
				// or InOut slot must stay Out/InOut in the pooled copy so that Program's
				// post-execution parameters.Clear() (which resets only In parameters to their
				// original value) leaves the script's computed result intact for the
				// write-back below. Copying every parameter as plain In would let Clear wipe
				// the Out/InOut result before WriteBackOutputsFrom could read it.
				// DeclaredType, not ParameterType: the stored type erases Nullable<T>, so copying
				// by it would re-declare a nullable slot as non-nullable and refuse its null.
				parameters[p.ParameterModifier, p.Name, p.DeclaredType] = p.GetValue();
			}
			parameters.EndBinding();

			return new ActorV2Invocation(_actor, _scriptForChk, _script, parameters, parametersAutoRented: false, parametersKeyed: true,
				_playbill, _playbillSchemaName, _playbillValues, writeBackTarget: source);
		}

		public ActorV2Invocation WithParameters(RentedParameter rentedParameter, Action<Parameters> configure)
		{
			ArgumentNullException.ThrowIfNull(configure);
			if (rentedParameter.Actor != _actor) throw new ArgumentException("LeaseParameter does not belong to this actor.", nameof(rentedParameter));

			var parameters = rentedParameter.Parameters;
			configure(parameters);

			// External lease: rented/returned keyless (RentedParameter has no script
			// in its Rent), hence parametersKeyed: false.
			return new ActorV2Invocation(_actor, _scriptForChk, _script, parameters, parametersAutoRented: false, parametersKeyed: false,
				_playbill, _playbillSchemaName, _playbillValues);
		}

		// Playbill values setter. Only valid when this Invocation was constructed
		// via Performance.Using(...) with a playbill attached. Builds a fresh
		// Parameters instance from the schema's canonical declarations text and
		// hands it to the dev to configure via the V2 indexer pattern.
		public ActorV2Invocation WithPlaybill(Action<Parameters> configure)
		{
			ArgumentNullException.ThrowIfNull(configure);
			if (_playbill == null) throw new LanguageException("WithPlaybill called but Performance has no Playbill schema. Declare one via Performance.Playbill(...) first.");
			if (_playbillSchemaName == null) throw new LanguageException("WithPlaybill called but no schema is currently selected on the Performance.");

			string declarations = _playbill.GetSchemaDeclarations(_playbillSchemaName);
			if (declarations == null) throw new LanguageException($"Playbill schema '{_playbillSchemaName}' is not registered.");

			// Strip '?' from optional field names before passing to Parameters parser.
			// The '?' is a Playbill marker and lives only in the canonical declarations
			// text — V2's Parameters parser treats it as an unknown character.
			string parseableDeclarations = declarations.Replace("?:", ":");
			var playbillValues = new Parameters(parseableDeclarations);

			// Pre-initialize every declared field with its type default. The shared
			// Parameters serializer rejects null Values, so any optional field the
			// dev does NOT set explicitly inside `configure` must arrive at
			// SerializeForTransport with a non-null value. The dev's configure
			// callback then overwrites whatever fields it cares about; the rest
			// stays at type default and round-trips cleanly through the wire.
			PreInitializeDefaults(playbillValues);

			configure(playbillValues);

			// A playbill carries audit metadata — frozen In values only. Reject any
			// Out/InOut/Eval the configure callback may have injected via the raw
			// Parameters indexer (which otherwise creates a slot of any modifier).
			PlaybillParameterGuard.EnsureInputOnly(playbillValues, _playbillSchemaName);

			return new ActorV2Invocation(_actor, _scriptForChk, _script, _parameters, _parametersAutoRented, _parametersKeyed,
				_playbill, _playbillSchemaName, playbillValues);
		}

		public string PerformCheckThenCommand()
		{
			if (string.IsNullOrEmpty(_script)) throw new LanguageException($"{nameof(PerformCheckThenCommand)} must be used with a script to be executed.");
			if (string.IsNullOrEmpty(_scriptForChk)) throw new LanguageException($"{nameof(PerformCheckThenCommand)} should not be used with a check script that has a check condition. Use PerformCheckThenCommand instead.");

			var parameters = _parameters;
			var autoRented = _parametersAutoRented;
			if (parameters == null)
			{
				parameters = _actor.Handler.ParametersPool.Rent(_script);
				// Nothing is bound: the previous caller's slots must not reach this call.
				parameters.EndBinding();
				autoRented = true;
			}

			try
			{
				string output = _actor.Handler.PerformCheckThenActionCmd(_scriptForChk, _script, parameters, out long journaledEntryId);
				_writeBackTarget?.WriteBackOutputsFrom(parameters);
				WritePlaybillIfNeeded(journaledEntryId);
				return output;
			}
			catch (Exception ex)
			{
				ReportFailure(ex, parameters, isQuery: false);
				throw;
			}
			finally
			{
				// Only an instance rented BY SHAPE for this invocation (auto-rent or
				// WithParameters(configure)/WithParameters(source)) is returned here, under
				// key _script (shape invariant per operation). An external RentedParameter
				// lease is only borrowed: its holder reads the Out values after the Perform
				// and its Dispose returns the instance. Returning it here too put it back on
				// the free stack while the holder still used it, so the next keyless renter
				// (another lease, or a Reaction's matching) was handed the same instance.
				if (autoRented || _parametersKeyed)
				{
					_actor.Handler.ParametersPool.Return(_script, parameters);
				}
			}
		}

		public string PerformCommand()
		{
			if (string.IsNullOrEmpty(_script)) throw new LanguageException($"{nameof(PerformCommand)} must be used with a script to be executed.");
			if (!string.IsNullOrEmpty(_scriptForChk)) throw new LanguageException("PerformQuery should not be used with a script that has a check condition. Use PerformCheckThenCommand instead.");

			var parameters = _parameters;
			var autoRented = _parametersAutoRented;
			if (parameters == null)
			{
				parameters = _actor.Handler.ParametersPool.Rent(_script);
				// Nothing is bound: the previous caller's slots must not reach this call.
				parameters.EndBinding();
				autoRented = true;
			}

			try
			{
				string output = _actor.Handler.PerformActionCmd(_script, parameters, out long journaledEntryId);
				_writeBackTarget?.WriteBackOutputsFrom(parameters);
				WritePlaybillIfNeeded(journaledEntryId);
				return output;
			}
			catch (Exception ex)
			{
				ReportFailure(ex, parameters, isQuery: false);
				throw;
			}
			finally
			{
				// Only an instance rented BY SHAPE for this invocation (auto-rent or
				// WithParameters(configure)/WithParameters(source)) is returned here, under
				// key _script (shape invariant per operation). An external RentedParameter
				// lease is only borrowed: its holder reads the Out values after the Perform
				// and its Dispose returns the instance. Returning it here too put it back on
				// the free stack while the holder still used it, so the next keyless renter
				// (another lease, or a Reaction's matching) was handed the same instance.
				if (autoRented || _parametersKeyed)
				{
					_actor.Handler.ParametersPool.Return(_script, parameters);
				}
			}
		}

		public string PerformQuery()
		{
			return PerformQueryCapturing(capture: null);
		}

		// The query's document in a pooled buffer instead of a string: it is copied while the
		// read lock is held, and the caller writes it out after the lock is released and
		// disposes it. Meant for large documents, whose string would land on the large object
		// heap on every call.
		public RentedOutput PerformQueryRented()
		{
			var capture = new RentedOutput();
			try
			{
				PerformQueryCapturing(capture);
				return capture;
			}
			catch
			{
				capture.Dispose();
				throw;
			}
		}

		private string PerformQueryCapturing(RentedOutput capture)
		{
			if (string.IsNullOrEmpty(_script)) throw new LanguageException($"{nameof(PerformQuery)} must be used with a script to be executed.");
			if (!string.IsNullOrEmpty(_scriptForChk)) throw new LanguageException("PerformQuery should not be used with a script that has a check condition. Use PerformCheckThenCommand instead.");

			var parameters = _parameters;
			var autoRented = _parametersAutoRented;
			if (parameters == null)
			{
				parameters = _actor.Handler.ParametersPool.Rent(_script);
				// Nothing is bound: the previous caller's slots must not reach this call.
				parameters.EndBinding();
				autoRented = true;
			}

			try
			{
				string output;
				if (capture == null)
				{
					output = _actor.Handler.PerformActionQry(_script, parameters);
				}
				else
				{
					_actor.Handler.PerformActionQryInto(_script, parameters, capture);
					output = string.Empty;
				}
				_writeBackTarget?.WriteBackOutputsFrom(parameters);
				return output;
			}
			catch (Exception ex)
			{
				ReportFailure(ex, parameters, isQuery: true);
				throw;
			}
			finally
			{
				// Only an instance rented BY SHAPE for this invocation (auto-rent or
				// WithParameters(configure)/WithParameters(source)) is returned here, under
				// key _script (shape invariant per operation). An external RentedParameter
				// lease is only borrowed: its holder reads the Out values after the Perform
				// and its Dispose returns the instance. Returning it here too put it back on
				// the free stack while the holder still used it, so the next keyless renter
				// (another lease, or a Reaction's matching) was handed the same instance.
				if (autoRented || _parametersKeyed)
				{
					_actor.Handler.ParametersPool.Return(_script, parameters);
				}
			}
		}

		// Reported while the parameters still hold this call's values: they return to the
		// pool right after.
		private void ReportFailure(Exception failure, Parameters parameters, bool isQuery)
		{
			_actor.ReportFailure(failure, _scriptForChk ?? string.Empty, _script, isQuery, parameters, _playbillValues);
		}

		// Second-write: after the actor's journal write succeeds, persist the
		// playbill record using the EntryId the handler just allocated. Let-it-fail
		// policy (signed in project_playbill_design.md): if this write throws,
		// the journal entry remains and the exception propagates to the caller —
		// gap detection via LEFT JOIN forensic query.
		//
		// The record is keyed by the entry THIS command journaled, as the handler reports it
		// from under the write lock. A command that journaled nothing (a check-then-command
		// whose check refused it) has no entry to audit, so no record is written: keying it by
		// the handler's current EntryId filed it under the previous command's entry, and once
		// the lock is released that EntryId may also belong to a concurrent command.
		private void WritePlaybillIfNeeded(long journaledEntryId)
		{
			if (_playbill == null) return;
			if (_playbillValues == null) return; // dev did not chain WithPlaybill — permissive policy
			if (journaledEntryId <= 0) return;

			_playbill.WriteRecord(journaledEntryId, _playbillSchemaName, _playbillValues);
		}

		private static void PreInitializeDefaults(Parameters values)
		{
			foreach (var p in values)
			{
				// Playbill final refactor: there is no longer a SystemParameter (including Now) — everything is user.
				var t = p.ParameterType;
				if (t == typeof(string)) values[p.Name, typeof(string)] = string.Empty;
				else if (t == typeof(int)) values[p.Name, typeof(int)] = 0;
				else if (t == typeof(long)) values[p.Name, typeof(long)] = 0L;
				else if (t == typeof(bool)) values[p.Name, typeof(bool)] = false;
				else if (t == typeof(decimal)) values[p.Name, typeof(decimal)] = 0m;
				else if (t == typeof(double)) values[p.Name, typeof(double)] = 0.0;
				else if (t == typeof(DateTime)) values[p.Name, typeof(DateTime)] = DateTime.MinValue;
			}
		}
	}
}
