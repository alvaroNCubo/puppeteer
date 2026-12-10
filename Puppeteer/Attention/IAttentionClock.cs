using System;

namespace Puppeteer.Attention
{
	// The clock port of the attention mechanism (`remember`). It separates the
	// subject's commitments from the substrate that keeps time, the way ITransport
	// separates causation from delivery.
	//
	// The port promises LIVENESS and nothing else: it knocks on the actor at least
	// once, approximately `delay` after the request. It does not promise punctuality,
	// exactly-once (duplicate knocks are legal), never-early (an early knock is
	// legal), or ordering. It is not a source of truth: every appointment it holds
	// is derivable from the actor's journal, so losing the clock's state degrades the
	// actor to lateness, never to error.
	//
	// No DateTime crosses this boundary. The actor computes the wait in its own frame
	// and hands the clock a duration; the clock hands back a contentless knock. The
	// actor then reads its own Now and decides whether the appointment is due. The
	// clock therefore needs only a monotonic timer, never a calendar or a time zone.
	public interface IAttentionClock
	{
		// Knock on the actor once `delay` has elapsed. Re-scheduling an appointment
		// id that is already pending replaces its due time.
		void ScheduleWake(string actorName, long appointmentId, TimeSpan delay);

		// Optimization only: the substrate ignores a knock for an appointment that
		// no longer exists, so correctness never depends on this being honored.
		void CancelWake(string actorName, long appointmentId);

		// Registers the handler the clock invokes when an appointment is due. The
		// actor registers itself on assignment (see ActorHandler.AttentionClock).
		void RegisterWakeHandler(Action<WakeCall> handler);
	}

	// A contentless knock: which actor, which appointment. It carries no time — the
	// actor consults its own clock on arrival.
	public readonly record struct WakeCall(string ActorName, long AppointmentId);
}
