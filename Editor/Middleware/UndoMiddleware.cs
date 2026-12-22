using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading.Tasks;
using GameObjectOps;
using UnityEditor;

namespace EnOps
{
    internal sealed class UndoMiddleware : ICliMiddleware
    {
        /// <summary>
        /// True while BatchExecutor holds an outer atomic UndoGroup so nested steps do not allocate redundant sub-groups.
        /// </summary>
        internal static bool IsOuterBatchTransactionActive { get; set; }

        public async Task<CliResult> InvokeAsync(CommandEntry entry, CliContext ctx, Func<Task<CliResult>> next)
        {
            bool wrapUndo = !IsOuterBatchTransactionActive
                            && entry.Attribute.Mutates
                            && entry.Attribute.Thread == ThreadAffinity.Main
                            && !EditorApplication.isPlaying
                            && !ctx.DryRun;

            int undoGroup = -1;
            if (wrapUndo)
            {
                Undo.IncrementCurrentGroup();
                undoGroup = Undo.GetCurrentGroup();
                Undo.SetCurrentGroupName($"enops: {entry.Name}");
            }

            try
            {
                var result = await next();
                if (wrapUndo && undoGroup >= 0)
                {
                    if (result.Ok)
                        Undo.CollapseUndoOperations(undoGroup);
                    else
                        Undo.RevertAllDownToGroup(undoGroup);
                }

                return result;
            }
            catch (Exception ex)
            {
                var actual = ex is TargetInvocationException tie && tie.InnerException != null
                    ? tie.InnerException
                    : ex;

                bool rolledBack = false;
                if (wrapUndo && undoGroup >= 0)
                {
                    Undo.RevertAllDownToGroup(undoGroup);
                    rolledBack = true;
                }

                return MapExceptionToResult(actual, rolledBack);
            }
        }

        private static CliResult MapExceptionToResult(Exception ex, bool rolledBack)
        {
            if (ex is CliCommandException cce)
                return CliResult.Fail(cce.Code, cce.Message, cce.ErrorData);
            if (ex is PrefabInstanceLockedException)
                return CliResult.Fail("prefab_instance_locked", ex.Message);
            if (ex is KeyNotFoundException || ex is System.IO.FileNotFoundException)
                return CliResult.Fail("not_found", ex.Message);
            if (ex is GameObjectOps.AmbiguousMatchException || ex is System.Reflection.AmbiguousMatchException)
                return CliResult.Fail("ambiguous", ex.Message);
            if (ex is FormatException || ex is ArgumentException)
                return CliResult.Fail("invalid_arg", ex.Message);

            return CliResult.Fail(
                rolledBack ? "rolled_back" : "exception",
                rolledBack ? $"{ex.Message} (UndoGroup rolled back cleanly)" : ex.Message);
        }
    }
}
