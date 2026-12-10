using System;
using System.Collections.Generic;
using System.Linq;

namespace Puppeteer.Attention
{
	// In-memory implementation of IAttentionClock for unit tests of actors that
	// remember without a real timer. Time is virtual: it only moves when a test
	// calls Advance, and every appointment whose due time has been reached is
	// knocked in due order. Knock delivers an early or duplicate knock on demand,
	// so tests can exercise the substrate's tolerance for both.
	//
	// It does not reorder, does not retry, does not introduce latency. A real clock
	// (a timer wheel, a scheduler service, an OS alarm) implements the same port
	// against wall time; this one only has to be predictable.
	public sealed class InMemoryAttentionClock : IAttentionClock
	{
		public sealed record ScheduledWake(string ActorName, long AppointmentId, TimeSpan DueAt);

		private readonly object gate = new object();
		private readonly List<ScheduledWake> scheduled = new List<ScheduledWake>();
		private Action<WakeCall> handler;
		private TimeSpan elapsed = TimeSpan.Zero;

		// Virtual time elapsed since the clock was created.
		public TimeSpan Elapsed
		{
			get { lock (gate) return elapsed; }
		}

		// Snapshot of the appointments not yet knocked, soonest first.
		public IReadOnlyList<ScheduledWake> Pending
		{
			get { lock (gate) return scheduled.OrderBy(s => s.DueAt).ToArray(); }
		}

		public void ScheduleWake(string actorName, long appointmentId, TimeSpan delay)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(actorName);
			if (appointmentId <= 0) throw new LanguageException($"appointmentId must be greater than zero, but was {appointmentId}.");
			if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;

			lock (gate)
			{
				scheduled.RemoveAll(s => s.AppointmentId == appointmentId && string.Equals(s.ActorName, actorName, StringComparison.Ordinal));
				scheduled.Add(new ScheduledWake(actorName, appointmentId, elapsed + delay));
			}
		}

		public void CancelWake(string actorName, long appointmentId)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(actorName);
			lock (gate)
			{
				scheduled.RemoveAll(s => s.AppointmentId == appointmentId && string.Equals(s.ActorName, actorName, StringComparison.Ordinal));
			}
		}

		public void RegisterWakeHandler(Action<WakeCall> handler)
		{
			ArgumentNullException.ThrowIfNull(handler);
			lock (gate) this.handler = handler;
		}

		// Move virtual time forward and knock for every appointment that became due,
		// soonest first. Returns how many knocks were delivered. The handler runs
		// OUTSIDE the lock: a knock typically schedules the next appointment, and that
		// re-entry must not deadlock against the delivery pass.
		public int Advance(TimeSpan by)
		{
			if (by < TimeSpan.Zero) throw new LanguageException("Virtual time cannot move backwards.");

			List<ScheduledWake> due;
			Action<WakeCall> current;
			lock (gate)
			{
				elapsed += by;
				TimeSpan cutoff = elapsed;
				due = scheduled.Where(s => s.DueAt <= cutoff).OrderBy(s => s.DueAt).ToList();
				scheduled.RemoveAll(s => s.DueAt <= cutoff);
				current = handler;
			}
			if (current == null) return 0;

			foreach (ScheduledWake wake in due)
			{
				current(new WakeCall(wake.ActorName, wake.AppointmentId));
			}
			return due.Count;
		}

		// Knock right now for one appointment regardless of its due time — the shape
		// of an early knock or a duplicate delivery. The appointment stays scheduled;
		// the substrate decides what the knock means.
		public void Knock(string actorName, long appointmentId)
		{
			ArgumentException.ThrowIfNullOrWhiteSpace(actorName);
			Action<WakeCall> current;
			lock (gate) current = handler;
			current?.Invoke(new WakeCall(actorName, appointmentId));
		}
	}
}
