using System;
using System.Threading;
using System.Threading.Tasks;
using Puppeteer;

namespace Choreography.StageManager
{
    // The fluent invocation of a Stage, shaped as the one an ActorV2 offers, so a host writes
    // the same code for a single actor and for a replicated one:
    //
    //   using (var lease = stage.RentedParameters())
    //   {
    //       await stage.Using(script).WithParameters(lease, p => ...).PerformCommandAsync(ct);
    //       var value = lease["name"].GetValue<T>();
    //   }
    //
    // It only gathers the call; the Perform* methods hand it to the Stage's existing perform
    // paths, so the Director executes it and a Cast forwards it (and writes the Director's
    // Out/InOut values back into the lease) exactly as a direct PerformCmd does.
    public readonly ref struct StageV2Invocation
    {
        private readonly StageManagerV2 _stage;
        private readonly string _scriptForChk;
        private readonly string _script;
        private readonly RentedParameter _lease;
        private readonly Action<Parameters> _configure;

        internal StageV2Invocation(StageManagerV2 stage, string script)
            : this(stage, string.Empty, script, null, null)
        {
        }

        internal StageV2Invocation(StageManagerV2 stage, string scriptForChk, string script)
            : this(stage, scriptForChk, script, null, null)
        {
        }

        private StageV2Invocation(StageManagerV2 stage, string scriptForChk, string script,
            RentedParameter lease, Action<Parameters> configure)
        {
            _stage = stage ?? throw new ArgumentNullException(nameof(stage));
            _scriptForChk = scriptForChk ?? throw new ArgumentNullException(nameof(scriptForChk));
            _script = script ?? throw new ArgumentNullException(nameof(script));
            _lease = lease;
            _configure = configure;
        }

        // Binds the values into the caller's lease, which outlives the call: after the
        // Perform completes the caller reads its Out/InOut slots by name, then disposes it.
        public StageV2Invocation WithParameters(RentedParameter rentedParameter, Action<Parameters> configure)
        {
            ArgumentNullException.ThrowIfNull(rentedParameter);
            ArgumentNullException.ThrowIfNull(configure);
            if (!_stage.Leases(rentedParameter)) throw new ArgumentException("The lease does not belong to this Stage.", nameof(rentedParameter));

            configure(rentedParameter.Parameters);

            return new StageV2Invocation(_stage, _scriptForChk, _script, rentedParameter, null);
        }

        // Binds input values only: the set is rented for this call and returned with it, so
        // an Out/InOut it declares is computed but cannot be read. Read them through a lease.
        public StageV2Invocation WithParameters(Action<Parameters> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);

            return new StageV2Invocation(_stage, _scriptForChk, _script, null, configure);
        }

        public Task<string> PerformCommandAsync(CancellationToken ct = default)
        {
            if (_scriptForChk.Length != 0) throw new LanguageException($"{nameof(PerformCommandAsync)} should not be used with a check script. Use {nameof(PerformCheckThenCommandAsync)} instead.");

            if (_lease != null)
            {
                return _stage.PerformCmd(_script, _lease.Parameters, DateTime.Now, StageManagerV2.DefaultIp, StageManagerV2.DefaultUser, ct);
            }
            if (_configure != null)
            {
                return _stage.PerformWithTransientParameters(string.Empty, _script, _configure, ct);
            }
            return _stage.PerformCmd(_script, ct);
        }

        public Task<string> PerformCheckThenCommandAsync(CancellationToken ct = default)
        {
            if (_scriptForChk.Length == 0) throw new LanguageException($"{nameof(PerformCheckThenCommandAsync)} must be used with a check script. Use {nameof(PerformCommandAsync)} instead.");

            if (_lease != null)
            {
                return _stage.PerformCheckThenCommand(_scriptForChk, _script, _lease.Parameters, DateTime.Now, StageManagerV2.DefaultIp, StageManagerV2.DefaultUser, ct);
            }
            if (_configure != null)
            {
                return _stage.PerformWithTransientParameters(_scriptForChk, _script, _configure, ct);
            }
            return _stage.PerformCheckThenCommand(_scriptForChk, _script, DateTime.Now, StageManagerV2.DefaultIp, StageManagerV2.DefaultUser, ct);
        }

        // A query runs on the member it is asked of, Director or Cast, against its own state.
        public string PerformQuery()
        {
            if (_scriptForChk.Length != 0) throw new LanguageException($"{nameof(PerformQuery)} should not be used with a check script.");

            if (_lease != null)
            {
                return _stage.PerformQry(_script, _lease.Parameters);
            }
            using (var transient = _stage.RentedParameters())
            {
                _configure?.Invoke(transient.Parameters);
                return _stage.PerformQry(_script, transient.Parameters);
            }
        }
    }
}
