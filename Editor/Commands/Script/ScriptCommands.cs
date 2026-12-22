using System.Threading.Tasks;
using UnityEditor.Compilation;

namespace EnOps.Commands
{
    internal static class ScriptCommands
    {
        [CliCommand("script exec-pe", Internal = true, Summary = "Internal PE execution transport for enops script eval/run")]
        public static Task<CliResult> ExecPe(
            [Arg] string hash,
            [Arg] string peBase64 = null,
            [Arg] bool cacheHit = false,
            [Arg] string scriptArgs = "{}")
        {
            return EvalExecutor.ExecuteCompiledPeAsync(hash, peBase64, cacheHit, scriptArgs);
        }

        [CliCommand("script recompile", Reload = true, Summary = "Request full Unity script compilation and track completion via ticket")]
        public static CliResult Recompile()
        {
            var ticket = Tickets.IssueCompileTicket("Requested script compilation...");
            CompilationPipeline.RequestScriptCompilation();
            return ticket;
        }
    }
}
