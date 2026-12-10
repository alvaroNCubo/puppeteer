using System;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Puppeteer;

namespace Ncubo.Puppeteer.Adapters.Http
{
	// Writes a query's rented document to the response as UTF-8 and returns its buffer to
	// the pool. The document was copied out of the actor while the read lock was held; the
	// write to the client happens here, after the lock is released, so a slow client never
	// holds the actor. The bytes and the content type are the ones a ContentResult with the
	// same document would send.
	public sealed class RentedOutputResult : IActionResult
	{
		private readonly RentedOutput document;
		private readonly string contentType;
		private readonly int statusCode;

		public RentedOutputResult(RentedOutput document, string contentType, int statusCode)
		{
			ArgumentNullException.ThrowIfNull(document);
			ArgumentNullException.ThrowIfNullOrWhiteSpace(contentType);
			this.document = document;
			this.contentType = contentType;
			this.statusCode = statusCode;
		}

		public async Task ExecuteResultAsync(ActionContext context)
		{
			ArgumentNullException.ThrowIfNull(context);
			try
			{
				HttpResponse response = context.HttpContext.Response;
				response.StatusCode = statusCode;
				response.ContentType = contentType;

				ReadOnlyMemory<char> text = document.Memory;
				if (text.IsEmpty) return;

				response.ContentLength = Encoding.UTF8.GetByteCount(text.Span);
				Encoding.UTF8.GetBytes(text.Span, response.BodyWriter);
				await response.BodyWriter.FlushAsync(context.HttpContext.RequestAborted);
			}
			finally
			{
				document.Dispose();
			}
		}
	}
}
