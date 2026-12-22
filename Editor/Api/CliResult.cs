using System;

namespace EnOps
{
    public sealed class CliResult
    {
        public bool Ok { get; set; } = true;
        public string Code { get; set; }
        public string Summary { get; set; }
        public object Data { get; set; }
        public string[] Artifacts { get; set; }
        public string PendingTicketId { get; set; }

        public static CliResult Success(string summary, object data = null, string[] artifacts = null)
        {
            return new CliResult
            {
                Ok = true,
                Summary = summary ?? "OK",
                Data = data,
                Artifacts = artifacts
            };
        }

        public static CliResult Pending(string ticketId, string summary = null)
        {
            return new CliResult
            {
                Ok = true,
                PendingTicketId = ticketId,
                Summary = summary ?? $"Pending ticket {ticketId}"
            };
        }

        public static CliResult Fail(string code, string summary, object data = null)
        {
            return new CliResult
            {
                Ok = false,
                Code = code ?? "exception",
                Summary = summary ?? "Command failed.",
                Data = data
            };
        }
    }

    public sealed class CliCommandException : Exception
    {
        public string Code { get; }
        public object ErrorData { get; }

        public CliCommandException(string code, string message, object errorData = null)
            : base(message)
        {
            Code = code;
            ErrorData = errorData;
        }
    }
}
