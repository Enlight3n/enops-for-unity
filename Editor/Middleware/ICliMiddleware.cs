using System;
using System.Threading.Tasks;

namespace EnOps
{
    internal interface ICliMiddleware
    {
        Task<CliResult> InvokeAsync(CommandEntry entry, CliContext ctx, Func<Task<CliResult>> next);
    }
}
