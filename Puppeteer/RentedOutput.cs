using System;
using System.Buffers;
using System.Text;

namespace Puppeteer
{
	// The rendered document of a query, held in a pooled buffer instead of a string.
	//
	// A query renders inside the actor's read lock, and turning a large document into a
	// string allocates it on the large object heap on every call; only a full collection
	// reclaims it, and a full collection stops every thread, the ones holding the lock
	// included. The document is copied into a buffer rented from the shared pool while the
	// lock is held, and the caller writes it wherever it goes (an HTTP response, a stream)
	// after the lock is released. Dispose returns the buffer; the document must not be read
	// after that.
	public sealed class RentedOutput : IDisposable
	{
		private char[] buffer;
		private int length;
		private bool filled;
		private bool disposed;

		internal RentedOutput() { }

		public int Length
		{
			get
			{
				ThrowIfUnreadable();
				return length;
			}
		}

		public ReadOnlySpan<char> Span
		{
			get
			{
				ThrowIfUnreadable();
				return buffer == null ? ReadOnlySpan<char>.Empty : buffer.AsSpan(0, length);
			}
		}

		public ReadOnlyMemory<char> Memory
		{
			get
			{
				ThrowIfUnreadable();
				return buffer == null ? ReadOnlyMemory<char>.Empty : buffer.AsMemory(0, length);
			}
		}

		public override string ToString() => new string(Span);

		internal void Fill(StringBuilder sink, int count)
		{
			ArgumentNullException.ThrowIfNull(sink);
			if (disposed) throw new ObjectDisposedException(nameof(RentedOutput));
			if (filled) throw new LanguageException($"A {nameof(RentedOutput)} holds the document of one perform; it cannot be filled twice.");
			if (count < 0 || count > sink.Length) throw new LanguageException($"Cannot copy {count} chars from a document of {sink.Length}.");

			if (count > 0)
			{
				buffer = ArrayPool<char>.Shared.Rent(count);
				sink.CopyTo(0, buffer, 0, count);
			}
			length = count;
			filled = true;
		}

		internal void FillEmpty()
		{
			if (disposed) throw new ObjectDisposedException(nameof(RentedOutput));
			if (filled) throw new LanguageException($"A {nameof(RentedOutput)} holds the document of one perform; it cannot be filled twice.");
			length = 0;
			filled = true;
		}

		public void Dispose()
		{
			if (disposed) return;
			disposed = true;
			if (buffer != null)
			{
				ArrayPool<char>.Shared.Return(buffer);
				buffer = null;
			}
			length = 0;
		}

		private void ThrowIfUnreadable()
		{
			if (disposed) throw new ObjectDisposedException(nameof(RentedOutput));
			if (!filled) throw new LanguageException($"The {nameof(RentedOutput)} has no document: its perform did not complete.");
		}
	}
}
