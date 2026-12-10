using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Mail;
using System.Text;
using Puppeteer;

namespace Choreography.Reporting
{
	public sealed class EmailSink
	{
		private readonly SmtpSettings smtp;
		private readonly IReadOnlyList<string> recipients;

		public EmailSink(SmtpSettings smtp, IReadOnlyList<string> recipients)
		{
			ArgumentNullException.ThrowIfNull(smtp);
			ArgumentNullException.ThrowIfNull(recipients);
			if (recipients.Count == 0) throw new ArgumentException("At least one recipient required", nameof(recipients));

			this.smtp = smtp;
			this.recipients = recipients;
		}

		public void Send(PerformError error, Exception exception)
		{
			ArgumentNullException.ThrowIfNull(error);
			ArgumentNullException.ThrowIfNull(exception);

			try
			{
				using var message = BuildMessage(error, exception);
				using var client = BuildClient();
				client.Send(message);
			}
			catch (Exception ex)
			{
				Debug.WriteLine($"[EmailSink] Failed to send error email: {ex.Message}");
			}
		}

		private MailMessage BuildMessage(PerformError error, Exception exception)
		{
			var message = new MailMessage
			{
				From = new MailAddress(smtp.From),
				Subject = BuildSubject(error, exception),
				Body = BuildBody(error, exception),
				IsBodyHtml = false
			};

			foreach (var recipient in recipients)
				message.To.Add(recipient);

			return message;
		}

		private SmtpClient BuildClient()
		{
			return new SmtpClient(smtp.Host, smtp.Port)
			{
				EnableSsl = smtp.UseSsl,
				Credentials = new NetworkCredential(smtp.Username, smtp.Password)
			};
		}

		private static string BuildSubject(PerformError error, Exception exception)
		{
			var kind = error.IsQuery ? "Qry" : "Cmd";
			return $"[{error.ActorName}|{kind}] {exception.GetType().Name}: {Truncate(exception.Message, 80)}";
		}

		private static string BuildBody(PerformError error, Exception exception)
		{
			var sb = new StringBuilder();
			sb.AppendLine($"Actor    : {error.ActorName}");
			sb.AppendLine($"Kind     : {(error.IsQuery ? "Query" : "Command")}");
			sb.AppendLine($"Error    : {error.GetType().Name}");
			if (error is DomainError domain && domain.Journaled)
			{
				sb.AppendLine($"EntryId  : {domain.EntryId}");
				sb.AppendLine($"Journaled: {domain.OccurredAt:O}");
				sb.AppendLine($"DSL line : {domain.CommandErrorLine}");
			}
			sb.AppendLine($"Host     : {Dns.GetHostName()}");
			sb.AppendLine();
			if (error.CheckScript.Length > 0)
			{
				sb.AppendLine("Check:");
				sb.AppendLine(error.CheckScript);
				sb.AppendLine();
			}
			sb.AppendLine("Script:");
			sb.AppendLine(error.Script);
			sb.AppendLine();
			sb.AppendLine("Arguments:");
			sb.AppendLine(error.Arguments.Length == 0 ? "  (none)" : error.Arguments);
			if (error.Playbill.Length > 0)
			{
				sb.AppendLine();
				sb.AppendLine("Playbill:");
				sb.AppendLine(error.Playbill);
			}
			sb.AppendLine();
			sb.AppendLine($"ErrorType : {exception.GetType().FullName}");
			sb.AppendLine($"Message   : {exception.Message}");
			sb.AppendLine();
			sb.AppendLine("StackTrace:");
			sb.AppendLine(exception.StackTrace);

			if (exception.InnerException != null)
			{
				sb.AppendLine();
				sb.AppendLine("InnerException:");
				sb.AppendLine(exception.InnerException.ToString());
			}

			return sb.ToString();
		}

		private static string Truncate(string value, int maxLength)
		{
			if (value == null) return string.Empty;
			return value.Length <= maxLength ? value : value.Substring(0, maxLength) + "...";
		}
	}
}
