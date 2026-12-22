using System.Collections.Generic;
using System.IO;
using GameObjectOps;

namespace EnOps.Commands
{
    internal static class OpsCommands
    {
        [CliCommand("ops apply", Mutates = true, Summary = "Execute declarative <Create> or <Patch> XML transaction on any TargetUri")]
        public static CliResult Apply(
            CliContext ctx,
            [Arg(Pos = 0)] TargetUri target,
            [Arg] string xml = null,
            [Arg] string file = null)
        {
            string payload = xml;
            if (string.IsNullOrWhiteSpace(payload) && !string.IsNullOrWhiteSpace(file))
            {
                var full = Path.IsPathRooted(file) ? file : Path.Combine(EndpointFile.ProjectRoot, file);
                if (!File.Exists(full))
                    return CliResult.Fail("not_found", $"XML file not found: '{full}'.");
                payload = File.ReadAllText(full);
            }

            if (string.IsNullOrWhiteSpace(payload))
                return CliResult.Fail("invalid_arg", "Provide either '--xml <xml>' or '--file <path.xml>'.");

            var res = OpsEngine.Apply(target, payload, new OpsOptions { DryRun = ctx.DryRun });
            return CliResult.Success(
                $"Applied {res.ExecutedSteps.Count} step(s) on {res.HostKind} target '{target.Raw}' (rollbackSupported={res.SupportsRollback}).",
                res);
        }

        [CliCommand("ops set", Mutates = true, Summary = "Assign key=value properties on any TargetUri (scene, .prefab, stage, play, importer:, settings:) with rollback")]
        public static CliResult Set(
            CliContext ctx,
            [Arg(Pos = 0)] TargetUri target,
            Dictionary<string, string> kv)
        {
            if (kv == null || kv.Count == 0)
                return CliResult.Fail("invalid_arg", "Provide at least one key=value pair (e.g. m_Color=#FF5500 or fixedTimestep=0.02).");

            var res = OpsEngine.Set(target, kv, new OpsOptions { DryRun = ctx.DryRun });
            return CliResult.Success(res.ExecutedSteps[0], res);
        }

        [CliCommand("ops inspect", Summary = "Export structured read-only tree or serialized properties for any TargetUri")]
        public static CliResult Inspect(
            [Arg(Pos = 0)] TargetUri target,
            [Arg] int depth = 3,
            [Arg] bool props = false,
            [Arg] string filter = null)
        {
            var data = Inspector.Export(target, new InspectOptions
            {
                MaxDepth = depth,
                IncludeProperties = props,
                ComponentFilter = filter
            });
            return CliResult.Success($"Inspected '{target.Raw}'.", data);
        }

        [CliCommand("ops schema", Summary = "Return XML grammar & host rollback table, or list serializable fields for [type]")]
        public static CliResult Schema([Arg(Pos = 0)] string type = null)
        {
            var data = OpsEngine.GetSchema(type);
            return string.IsNullOrWhiteSpace(type)
                ? CliResult.Success("GameObjectOps XML & host rollback schema.", data)
                : CliResult.Success($"Serializable schema for '{type}'.", data);
        }
    }
}
