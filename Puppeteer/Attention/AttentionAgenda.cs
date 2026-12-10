using System;
using System.Collections.Generic;
using System.Linq;

namespace Puppeteer.Attention
{
	// The subject's pending commitments (`remember`), held in memory by the actor
	// incarnation that armed or replayed them. It is a structure of the substrate,
	// not a record: nothing persists it, and no backend owns it. The journal already
	// says everything it holds — the arming act carries the schedule, each activation
	// carries its attempt number, the settling sentence carries the early close — so
	// every rehydration starts from an empty agenda and rebuilds it from the journal
	// alone (ActorHandler.RearmPendingAppointments).
	internal sealed class AttentionAgenda
	{
		private readonly object gate = new object();
		private readonly Dictionary<long, Appointment> rows = new Dictionary<long, Appointment>();

		// Insert or replace the row for appointment.AppointmentId.
		internal void Upsert(Appointment appointment)
		{
			ArgumentNullException.ThrowIfNull(appointment);
			lock (gate) rows[appointment.AppointmentId] = appointment;
		}

		internal bool TryGet(long appointmentId, out Appointment appointment)
		{
			lock (gate) return rows.TryGetValue(appointmentId, out appointment);
		}

		// Append every row that is neither settled nor exhausted, ascending by
		// AppointmentId (arming order).
		internal void ReadPending(List<Appointment> result)
		{
			ArgumentNullException.ThrowIfNull(result);
			lock (gate)
			{
				foreach (Appointment row in rows.Values.Where(r => r.IsPending).OrderBy(r => r.AppointmentId))
				{
					result.Add(row);
				}
			}
		}

		internal int PendingCount
		{
			get { lock (gate) return rows.Values.Count(r => r.IsPending); }
		}

		// ---- The entries each commitment is made of ----
		//
		// A commitment is a group of journal entries: the act that armed it (its EntryId
		// is the commitment's id), every activation (each carries armedEntryId and its
		// attempt), and the settling sentence when an until/while clause closed it. Replay
		// rebuilds the row from that group, so eliding part of it changes what a rebuilt
		// subject does (ActorHandler.RequireElisionKeepsCommitmentsWhole). The membership
		// is noted as the entries are written and again as replay re-applies them, so it
		// is rebuilt from the journal exactly like the rows. An entry already elided is
		// not replayed and therefore not noted: a group elided whole is simply unknown.
		private readonly HashSet<long> armings = new HashSet<long>();
		private readonly Dictionary<long, List<long>> membersByCommitment = new Dictionary<long, List<long>>();
		private readonly Dictionary<long, long> commitmentByMember = new Dictionary<long, long>();

		internal bool HasCommitments
		{
			get { lock (gate) return armings.Count > 0; }
		}

		internal void NoteArming(long appointmentId)
		{
			if (appointmentId <= 0) throw new LanguageException($"appointmentId must be greater than zero, but was {appointmentId}.");
			lock (gate) armings.Add(appointmentId);
		}

		// An activation or the settling sentence of a commitment. Ignored when the
		// commitment's arming act is unknown: an entry that names a commitment nobody
		// armed belongs to no group. Idempotent, so a re-replay of the same entry is
		// harmless.
		internal void NoteMember(long appointmentId, long entryId)
		{
			if (appointmentId <= 0) throw new LanguageException($"appointmentId must be greater than zero, but was {appointmentId}.");
			if (entryId <= 0) throw new LanguageException($"entryId must be greater than zero, but was {entryId}.");
			lock (gate)
			{
				if (!armings.Contains(appointmentId)) return;
				if (entryId == appointmentId || commitmentByMember.ContainsKey(entryId)) return;
				if (!membersByCommitment.TryGetValue(appointmentId, out List<long> members))
				{
					members = new List<long>();
					membersByCommitment[appointmentId] = members;
				}
				members.Add(entryId);
				commitmentByMember[entryId] = appointmentId;
			}
		}

		// Append the commitments `entryId` is part of: the one it arms, the one it
		// activates or settles, or both (an activation whose body arms another).
		internal void ReadCommitmentsOf(long entryId, ICollection<long> result)
		{
			ArgumentNullException.ThrowIfNull(result);
			lock (gate)
			{
				if (armings.Contains(entryId) && !result.Contains(entryId)) result.Add(entryId);
				if (commitmentByMember.TryGetValue(entryId, out long appointmentId) && !result.Contains(appointmentId)) result.Add(appointmentId);
			}
		}

		// Append every entry of the commitment: its arming act first, then its
		// activations and settling sentence in journal order.
		internal void ReadEntriesOf(long appointmentId, List<long> result)
		{
			ArgumentNullException.ThrowIfNull(result);
			lock (gate)
			{
				result.Add(appointmentId);
				if (membersByCommitment.TryGetValue(appointmentId, out List<long> members))
				{
					foreach (long member in members.OrderBy(m => m)) result.Add(member);
				}
			}
		}

		// Over means settled or exhausted: no entry will ever join the group again. A
		// commitment armed but not yet entered as a row (the arming act is journaled, the
		// post-commit drain has not run yet) is still pending.
		internal bool IsOver(long appointmentId)
		{
			lock (gate) return rows.TryGetValue(appointmentId, out Appointment row) && !row.IsPending;
		}
	}
}
