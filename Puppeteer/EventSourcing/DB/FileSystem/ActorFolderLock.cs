using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace Puppeteer.EventSourcing.DB.FileSystem
{
	// The FileSystem journal has exactly one writer. Nothing used to enforce it across
	// processes: two processes whose actors resolve to the same folder (replicas of one
	// Stage pointed at a shared volume, a deployment that starts the new instance before
	// stopping the old one) both appended to the same active file, each from its own view
	// of the tail, and the records of one overwrote the records of the other with no error
	// on either side.
	//
	// The claim is taken when a storage instance BECOMES the writer -- its first append --
	// not when it opens. Opening while another process writes is legitimate: a successor
	// opens the canonical journal as a follower and catches up while its predecessor still
	// serves, and only writes after the handover. So the claim is the proof of the handover:
	// a successor whose predecessor has not let go is refused at its first write, and the
	// journal is left to the predecessor.
	//
	// The claim is an operating-system lock on a file inside the actor's folder. FileShare.None
	// is a share-mode lock on Windows and an exclusive flock on Unix. The operating system
	// releases it when the handle closes, including when the process dies, so a crashed writer
	// never leaves the folder claimed. Known limits, all of the runtime and not of this class:
	// .NET disables file locking on Browser/WASI (and by default on iOS/tvOS), and on Unix it
	// ignores a filesystem that answers ENOTSUP to flock; there the claim is taken and
	// protects nothing.
	//
	// Inside one process the claim is shared by every instance on the same folder (reference
	// counted): the exclusion is between processes. Instances of one process are the host's
	// own to sequence -- a rebuilt actor opened over a stopped one, a successor started in
	// the same process -- and a lock between them would only turn an orderly restart into a
	// refusal while the stopped instance waits for the garbage collector.
	//
	// The file also carries who holds it. It is a diagnostic for the refusal message, never
	// an authority: the authority is the lock itself.
	internal sealed class ActorFolderLock : IDisposable
	{
		internal const string FILE_NAME = "actor.lock";

		private sealed class Holding
		{
			internal FileStream Handle;
			internal int Claims;
		}

		private static readonly object registryLock = new();
		private static readonly Dictionary<string, Holding> held =
			new(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

		// A Stage member's journal is written only through its Stage: the Director executes
		// and a Cast applies what the Director replicates. Another instance of the same
		// process over that folder (a Performance or an actor opened on the member's path)
		// would journal acts no Director lived -- on a Cast, acts the Director never sees;
		// on the Director, acts never replicated -- and the members' journals would diverge
		// silently. The reference-counted claim above cannot tell them apart, since both are
		// in one process, so a running Stage member reserves its folder for its own storage
		// and any other writer of the process is refused at its first write.
		private static readonly Dictionary<string, object> reservedForStage =
			new(OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

		private readonly string key;
		private bool disposed;

		private ActorFolderLock(string key)
		{
			this.key = key;
		}

		internal static void ReserveForStage(string actorFolder, object owner)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(actorFolder);
			ArgumentNullException.ThrowIfNull(owner);

			string lockPath = Path.GetFullPath(Path.Combine(actorFolder, FILE_NAME));
			lock (registryLock) reservedForStage[lockPath] = owner;
		}

		internal static void ReleaseStageReservation(string actorFolder, object owner)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(actorFolder);
			ArgumentNullException.ThrowIfNull(owner);

			string lockPath = Path.GetFullPath(Path.Combine(actorFolder, FILE_NAME));
			lock (registryLock)
			{
				if (reservedForStage.TryGetValue(lockPath, out object reservedBy) && ReferenceEquals(reservedBy, owner))
					reservedForStage.Remove(lockPath);
			}
		}

		internal static ActorFolderLock Claim(string actorFolder, string actorName, object claimant)
		{
			ArgumentNullException.ThrowIfNullOrWhiteSpace(actorFolder);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(actorName);
			ArgumentNullException.ThrowIfNull(claimant);

			string lockPath = Path.GetFullPath(Path.Combine(actorFolder, FILE_NAME));
			lock (registryLock)
			{
				if (reservedForStage.TryGetValue(lockPath, out object reservedBy) && !ReferenceEquals(reservedBy, claimant))
					throw new LanguageException(
						$"Actor '{actorName}' cannot write its journal folder '{actorFolder}': a running Stage member of this process " +
						"journals into it. A Stage member's journal is written only through its Stage -- the Director executes the act " +
						"and a Cast applies what the Director replicates -- so a second writer would journal acts the other members " +
						"never see. Act through the Stage (stage.Using(...), or a role staged with stage.As<TRole>()) instead of an " +
						"actor or Performance opened over the member's folder.");

				if (held.TryGetValue(lockPath, out Holding holding))
				{
					holding.Claims++;
					return new ActorFolderLock(lockPath);
				}

				FileStream handle = OpenExclusive(lockPath, actorFolder, actorName);
				try
				{
					WriteHolder(handle);
				}
				catch (IOException)
				{
					// The holder description is a diagnostic; failing to write it leaves the
					// lock, which is what matters, in place.
				}

				held[lockPath] = new Holding { Handle = handle, Claims = 1 };
				return new ActorFolderLock(lockPath);
			}
		}

		public void Dispose()
		{
			lock (registryLock)
			{
				if (disposed) return;
				disposed = true;

				if (!held.TryGetValue(key, out Holding holding)) return;
				holding.Claims--;
				if (holding.Claims > 0) return;

				held.Remove(key);
				holding.Handle.Dispose();
			}
		}

		private static FileStream OpenExclusive(string lockPath, string actorFolder, string actorName)
		{
			ArgumentNullException.ThrowIfNull(lockPath);
			ArgumentNullException.ThrowIfNull(actorFolder);
			ArgumentNullException.ThrowIfNull(actorName);

			try
			{
				return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None);
			}
			// A Windows holder seen from a Linux process through a shared mount refuses the
			// open itself (EACCES) rather than the flock, so the refusal arrives as an access
			// error. A genuine permission problem lands here too; the message names both.
			catch (Exception refused) when (refused is UnauthorizedAccessException
				|| (refused is IOException && !(refused is FileNotFoundException) && !(refused is DirectoryNotFoundException) && !(refused is PathTooLongException)))
			{
				throw new LanguageException(
					$"Actor '{actorName}' cannot become the writer of its journal folder '{actorFolder}': another process " +
					$"holds it{DescribeHolder(lockPath)}, or the folder is not writable by this process. A FileSystem journal " +
					"accepts exactly one writer; two processes appending to one folder overwrite each other's records without " +
					"either being told. Give each instance its own folder (one per Stage node), or let the process that holds " +
					$"it exit before this one writes. ({refused.Message})");
			}
		}

		private static void WriteHolder(FileStream stream)
		{
			ArgumentNullException.ThrowIfNull(stream);

			string holder;
			using (Process current = Process.GetCurrentProcess())
				holder = $"pid={current.Id}; host={Environment.MachineName}; since={DateTime.UtcNow:O}";

			byte[] bytes = Encoding.UTF8.GetBytes(holder);
			stream.SetLength(0);
			stream.Write(bytes, 0, bytes.Length);
			stream.Flush(flushToDisk: false);
		}

		// Best effort. Windows refuses any read of a file another handle opened with
		// FileShare.None, so there the message goes without it; on Unix the lock is advisory
		// and the description is readable.
		private static string DescribeHolder(string lockPath)
		{
			ArgumentNullException.ThrowIfNull(lockPath);
			try
			{
				using var reader = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
				var buffer = new byte[512];
				int read = reader.Read(buffer, 0, buffer.Length);
				if (read <= 0) return "";
				return " (" + Encoding.UTF8.GetString(buffer, 0, read).Trim() + ")";
			}
			catch (Exception)
			{
				return "";
			}
		}
	}
}
