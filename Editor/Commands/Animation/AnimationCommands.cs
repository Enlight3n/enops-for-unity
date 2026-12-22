using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using GameObjectOps;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace EnOps.Commands
{
    /// <summary>
    /// AnimationClip authoring, AnimatorController state-machine topology inspection/mutation, and PlayMode Animator driving.
    /// </summary>
    internal static class AnimationCommands
    {
        #region Animation Commands

        /// <summary>
        /// Exports full structure of an AnimationClip (.anim), AnimatorController (.controller), or scene Animator component.
        /// </summary>
        [CliCommand("anim info", Summary = "Inspect an AnimationClip (curves/events), AnimatorController (params/layers/states/transitions), or scene Animator")]
        public static CliResult Inspect([Arg(Pos = 0)] string target)
        {
            var norm = target.Replace('\\', '/');
            ObjectResolver.EnsureAssetFreshOnDemand(norm);

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(norm);
            if (clip != null)
                return InspectClip(clip, norm);

            var ctrl = AssetDatabase.LoadAssetAtPath<AnimatorController>(norm);
            if (ctrl != null)
                return InspectController(ctrl, norm);

            var resolved = ObjectResolver.Resolve(target);
            if (resolved.Target is AnimationClip resClip)
                return InspectClip(resClip, AssetDatabase.GetAssetPath(resClip));
            if (resolved.Target is AnimatorController resCtrl)
                return InspectController(resCtrl, AssetDatabase.GetAssetPath(resCtrl));

            var animator = resolved.Target as Animator ?? resolved.GameObject?.GetComponent<Animator>();
            if (animator != null)
            {
                var runtimeCtrl = animator.runtimeAnimatorController as AnimatorController;
                object liveState = null;
                if (EditorApplication.isPlaying && animator.isActiveAndEnabled && animator.layerCount > 0)
                {
                    var st = animator.GetCurrentAnimatorStateInfo(0);
                    liveState = new { shortNameHash = st.shortNameHash, normalizedTime = Math.Round(st.normalizedTime, 3), length = st.length, loop = st.loop };
                }

                return CliResult.Success(
                    $"Animator on '{animator.name}' (controller='{animator.runtimeAnimatorController?.name ?? "<None>"}').",
                    new
                    {
                        gameObject = animator.name,
                        controller = animator.runtimeAnimatorController != null ? AssetDatabase.GetAssetPath(animator.runtimeAnimatorController) : null,
                        avatar = animator.avatar != null ? animator.avatar.name : null,
                        applyRootMotion = animator.applyRootMotion,
                        updateMode = animator.updateMode.ToString(),
                        liveLayer0 = liveState,
                        topology = runtimeCtrl != null ? BuildControllerModel(runtimeCtrl) : null
                    });
            }

            return CliResult.Fail("not_found", $"Target '{target}' did not resolve to an AnimationClip, AnimatorController, or Animator.");
        }

        /// <summary>
        /// Creates or mutates an AnimatorController asset (parameters, states, motion bindings, and state transitions).
        /// </summary>
        [CliCommand("anim controller", Mutates = true, PlayMode = PlayModeGate.Edit, Summary = "Create (--create) or edit an AnimatorController (--add-param name:Type --add-state S --set-clip S=path --add-trans A->B[:param=val])")]
        public static CliResult EditController(
            CliContext ctx,
            [Arg(Pos = 0)] string path,
            [Arg] bool create = false,
            [Arg] string addParam = null,
            [Arg] string addState = null,
            [Arg] string setClip = null,
            [Arg] string defaultState = null,
            [Arg] string addTrans = null)
        {
            var norm = path.Replace('\\', '/');
            if (!norm.EndsWith(".controller", StringComparison.OrdinalIgnoreCase))
                return CliResult.Fail("invalid_arg", $"Controller path '{norm}' must end with '.controller'.");

            AnimatorController ctrl = AssetDatabase.LoadAssetAtPath<AnimatorController>(norm);
            if (ctrl == null && !create)
                return CliResult.Fail("not_found", $"AnimatorController '{norm}' not found (pass --create to create it).");

            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Validated anim controller operation on '{norm}'.");

            var actions = new List<string>();
            if (ctrl == null)
            {
                var dir = Path.GetDirectoryName(Path.Combine(EndpointFile.ProjectRoot, norm));
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                ctrl = AnimatorController.CreateAnimatorControllerAtPath(norm);
                actions.Add("created");
            }

            if (!string.IsNullOrWhiteSpace(addParam))
            {
                foreach (var token in addParam.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var parts = token.Split(':');
                    var pName = parts[0].Trim();
                    var pTypeStr = parts.Length > 1 ? parts[1].Trim() : "Trigger";
                    if (!Enum.TryParse<AnimatorControllerParameterType>(pTypeStr, ignoreCase: true, out var pType))
                        return CliResult.Fail("invalid_arg", $"Invalid parameter type '{pTypeStr}'. Expected Float, Int, Bool, or Trigger.");
                    if (!ctrl.parameters.Any(p => p.name == pName))
                    {
                        ctrl.AddParameter(pName, pType);
                        actions.Add($"+param:{pName}({pType})");
                    }
                }
            }

            var sm = ctrl.layers[0].stateMachine;
            if (!string.IsNullOrWhiteSpace(addState))
            {
                foreach (var sName in addState.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var trimmed = sName.Trim();
                    if (FindState(sm, trimmed) == null)
                    {
                        sm.AddState(trimmed);
                        actions.Add($"+state:{trimmed}");
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(setClip))
            {
                int eq = setClip.IndexOf('=');
                if (eq <= 0)
                    return CliResult.Fail("invalid_arg", "Expected '--set-clip StateName=Assets/.../Clip.anim'.");
                var sName = setClip.Substring(0, eq).Trim();
                var clipPath = setClip.Substring(eq + 1).Trim().Replace('\\', '/');
                var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(clipPath);
                if (clip == null)
                    return CliResult.Fail("not_found", $"AnimationClip not found at '{clipPath}'.");
                var st = FindState(sm, sName) ?? sm.AddState(sName);
                st.motion = clip;
                actions.Add($"clip:{sName}={clip.name}");
            }

            if (!string.IsNullOrWhiteSpace(defaultState))
            {
                var st = FindState(sm, defaultState.Trim());
                if (st == null)
                    return CliResult.Fail("not_found", $"State '{defaultState}' not found on layer 0.");
                sm.defaultState = st;
                actions.Add($"defaultState={st.name}");
            }

            if (!string.IsNullOrWhiteSpace(addTrans))
            {
                // Format: Idle->Run or Idle->Run:Speed>0.1 or Idle->Attack:Fire
                string route = addTrans;
                string condExpr = null;
                int colon = addTrans.IndexOf(':');
                if (colon > 0)
                {
                    route = addTrans.Substring(0, colon);
                    condExpr = addTrans.Substring(colon + 1).Trim();
                }

                int arrow = route.IndexOf("->", StringComparison.Ordinal);
                if (arrow <= 0)
                    return CliResult.Fail("invalid_arg", "Expected '--add-trans FromState->ToState[:Condition]'.");

                var fromName = route.Substring(0, arrow).Trim();
                var toName = route.Substring(arrow + 2).Trim();
                var fromSt = FindState(sm, fromName) ?? throw new CliCommandException("not_found", $"Source state '{fromName}' not found.");
                var toSt = FindState(sm, toName) ?? throw new CliCommandException("not_found", $"Destination state '{toName}' not found.");

                var tr = fromSt.AddTransition(toSt);
                if (!string.IsNullOrEmpty(condExpr))
                {
                    tr.hasExitTime = false;
                    ApplyTransitionCondition(tr, condExpr);
                }

                actions.Add($"trans:{fromName}->{toName}");
            }

            EditorUtility.SetDirty(ctrl);
            AssetDatabase.SaveAssets();
            return CliResult.Success($"Updated AnimatorController '{norm}' ({string.Join(", ", actions)}).", BuildControllerModel(ctrl));
        }

        /// <summary>
        /// Creates or updates an AnimationClip (.anim) with frameRate, loopTime, and keyframe float curves.
        /// </summary>
        [CliCommand("anim clip", Mutates = true, PlayMode = PlayModeGate.Edit, Summary = "Create (--create) or edit an AnimationClip (.anim) (--fps 60 --loop true --curve relPath#Type.prop=t0:v0,t1:v1)")]
        public static CliResult EditClip(
            CliContext ctx,
            [Arg(Pos = 0)] string path,
            [Arg] bool create = false,
            [Arg] float fps = 0f,
            [Arg] string loop = null,
            [Arg] string curve = null)
        {
            var norm = path.Replace('\\', '/');
            if (!norm.EndsWith(".anim", StringComparison.OrdinalIgnoreCase))
                return CliResult.Fail("invalid_arg", $"Clip path '{norm}' must end with '.anim'.");

            var clip = AssetDatabase.LoadAssetAtPath<AnimationClip>(norm);
            if (clip == null && !create)
                return CliResult.Fail("not_found", $"AnimationClip '{norm}' not found (pass --create to create it).");
            if (ctx.DryRun)
                return CliResult.Success($"[dry-run] Validated anim clip operation on '{norm}'.");

            bool isNew = clip == null;
            if (isNew)
            {
                var dir = Path.GetDirectoryName(Path.Combine(EndpointFile.ProjectRoot, norm));
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                clip = new AnimationClip();
            }

            if (fps > 0f)
                clip.frameRate = fps;

            if (!string.IsNullOrWhiteSpace(loop) && bool.TryParse(loop, out var loopBool))
            {
                var settings = AnimationUtility.GetAnimationClipSettings(clip);
                settings.loopTime = loopBool;
                AnimationUtility.SetAnimationClipSettings(clip, settings);
            }

            if (!string.IsNullOrWhiteSpace(curve))
            {
                // Format: [relPath]#ComponentType.property=t0:v0,t1:v1
                int eq = curve.IndexOf('=');
                if (eq <= 0)
                    return CliResult.Fail("invalid_arg", "Expected '--curve [relPath]#ComponentType.property=t0:v0,t1:v1'.");

                var lhs = curve.Substring(0, eq).Trim();
                var rhs = curve.Substring(eq + 1).Trim();
                int hash = lhs.IndexOf('#');
                string relPath = hash >= 0 ? lhs.Substring(0, hash) : string.Empty;
                if (relPath == ".") relPath = string.Empty;
                string typeAndProp = hash >= 0 ? lhs.Substring(hash + 1) : lhs;
                int dot = typeAndProp.IndexOf('.');
                if (dot <= 0)
                    return CliResult.Fail("invalid_arg", "Curve spec requires 'ComponentType.propertyName'.");

                var compTypeName = typeAndProp.Substring(0, dot);
                var propName = typeAndProp.Substring(dot + 1);
                var compType = TypeCacheRegistry.ResolveComponentType(compTypeName)
                               ?? throw new CliCommandException("not_found", $"Component type '{compTypeName}' not found.");

                if (!ValueParser.TryParse(typeof(AnimationCurve), rhs, out var parsedCurve, out var cErr))
                    return CliResult.Fail("invalid_arg", cErr);

                var binding = EditorCurveBinding.FloatCurve(relPath, compType, propName);
                AnimationUtility.SetEditorCurve(clip, binding, (AnimationCurve)parsedCurve);
            }

            if (isNew)
                AssetDatabase.CreateAsset(clip, norm);
            else
                EditorUtility.SetDirty(clip);

            AssetDatabase.SaveAssets();
            return InspectClip(clip, norm);
        }

        /// <summary>
        /// Drives a runtime Animator in PlayMode (playing a state and/or setting Animator parameters).
        /// </summary>
        [CliCommand("anim play", PlayMode = PlayModeGate.Play, Summary = "Play an Animator state or set parameters (param=val) on a live GameObject in PlayMode")]
        public static CliResult PlayRuntime(
            [Arg(Pos = 0)] TargetUri target,
            [Arg(Pos = 1)] string state = null,
            [Arg] int layer = 0,
            [Arg] float normalizedTime = 0f,
            Dictionary<string, string> kv = null)
        {
            var resolved = ObjectResolver.Resolve(target);
            var animator = resolved.Target as Animator ?? resolved.GameObject?.GetComponent<Animator>();
            if (animator == null)
                return CliResult.Fail("not_found", $"No Animator found on '{target.Raw}'.");

            if (kv != null)
            {
                foreach (var pair in kv)
                    AssignAnimatorParameter(animator, pair.Key, pair.Value);
            }

            if (!string.IsNullOrWhiteSpace(state))
                animator.Play(state, layer, normalizedTime);

            animator.Update(0f);
            var info = animator.GetCurrentAnimatorStateInfo(layer);
            return CliResult.Success(
                $"Animator '{animator.name}' updated (stateHash={info.shortNameHash}, normTime={info.normalizedTime:F2}).",
                new { shortNameHash = info.shortNameHash, normalizedTime = Math.Round(info.normalizedTime, 3), length = info.length, loop = info.loop });
        }

        #endregion

        #region Helpers

        private static CliResult InspectClip(AnimationClip clip, string path)
        {
            var settings = AnimationUtility.GetAnimationClipSettings(clip);
            var floatCurves = AnimationUtility.GetCurveBindings(clip)
                .Select(b => new { path = b.path, type = b.type?.Name, property = b.propertyName, keys = AnimationUtility.GetEditorCurve(clip, b)?.length ?? 0 })
                .ToArray();
            var objCurves = AnimationUtility.GetObjectReferenceCurveBindings(clip)
                .Select(b => new { path = b.path, type = b.type?.Name, property = b.propertyName, keys = AnimationUtility.GetObjectReferenceCurve(clip, b)?.Length ?? 0 })
                .ToArray();

            var data = new
            {
                name = clip.name,
                path,
                lengthSec = Math.Round(clip.length, 4),
                frameRate = clip.frameRate,
                loopTime = settings.loopTime,
                eventsCount = clip.events?.Length ?? 0,
                floatCurves,
                objectCurves = objCurves
            };

            return CliResult.Success(
                $"AnimationClip '{clip.name}' ({data.lengthSec}s @ {clip.frameRate}fps, loop={data.loopTime}, curves={floatCurves.Length + objCurves.Length}).",
                data);
        }

        private static CliResult InspectController(AnimatorController ctrl, string path)
        {
            var model = BuildControllerModel(ctrl);
            return CliResult.Success(
                $"AnimatorController '{ctrl.name}' (params={ctrl.parameters.Length}, layers={ctrl.layers.Length}).",
                new { name = ctrl.name, path, topology = model });
        }

        private static object BuildControllerModel(AnimatorController ctrl)
        {
            var parameters = ctrl.parameters
                .Select(p => new { name = p.name, type = p.type.ToString(), defaultFloat = p.defaultFloat, defaultInt = p.defaultInt, defaultBool = p.defaultBool })
                .ToArray();

            var layers = ctrl.layers.Select(l =>
            {
                var sm = l.stateMachine;
                var states = sm.states.Select(cs =>
                {
                    var s = cs.state;
                    return new
                    {
                        name = s.name,
                        motion = s.motion != null ? s.motion.name : null,
                        speed = s.speed,
                        transitions = s.transitions.Select(t => new
                        {
                            destination = t.destinationState != null ? t.destinationState.name : (t.isExit ? "<Exit>" : "<StateMachine>"),
                            hasExitTime = t.hasExitTime,
                            exitTime = t.exitTime,
                            duration = t.duration,
                            conditions = t.conditions.Select(c => $"{c.parameter} {c.mode} {c.threshold}").ToArray()
                        }).ToArray()
                    };
                }).ToArray();

                return new
                {
                    name = l.name,
                    defaultWeight = l.defaultWeight,
                    defaultState = sm.defaultState != null ? sm.defaultState.name : null,
                    stateCount = states.Length,
                    states
                };
            }).ToArray();

            return new { parameters, layers };
        }

        private static AnimatorState FindState(AnimatorStateMachine sm, string name)
        {
            foreach (var cs in sm.states)
            {
                if (string.Equals(cs.state.name, name, StringComparison.Ordinal))
                    return cs.state;
            }

            return null;
        }

        private static void ApplyTransitionCondition(AnimatorStateTransition tr, string expr)
        {
            if (expr.IndexOf(">", StringComparison.Ordinal) > 0)
            {
                var p = expr.Split('>');
                tr.AddCondition(AnimatorConditionMode.Greater, float.Parse(p[1].Trim(), CultureInfo.InvariantCulture), p[0].Trim());
            }
            else if (expr.IndexOf("<", StringComparison.Ordinal) > 0)
            {
                var p = expr.Split('<');
                tr.AddCondition(AnimatorConditionMode.Less, float.Parse(p[1].Trim(), CultureInfo.InvariantCulture), p[0].Trim());
            }
            else if (expr.IndexOf("=", StringComparison.Ordinal) > 0)
            {
                var p = expr.Split('=');
                var val = p[1].Trim();
                if (bool.TryParse(val, out var b))
                    tr.AddCondition(b ? AnimatorConditionMode.If : AnimatorConditionMode.IfNot, 0f, p[0].Trim());
                else
                    tr.AddCondition(AnimatorConditionMode.Equals, float.Parse(val, CultureInfo.InvariantCulture), p[0].Trim());
            }
            else
            {
                tr.AddCondition(AnimatorConditionMode.If, 0f, expr.Trim());
            }
        }

        private static void AssignAnimatorParameter(Animator animator, string name, string val)
        {
            foreach (var p in animator.parameters)
            {
                if (!string.Equals(p.name, name, StringComparison.Ordinal))
                    continue;

                switch (p.type)
                {
                    case AnimatorControllerParameterType.Trigger:
                        if (string.Equals(val, "false", StringComparison.OrdinalIgnoreCase) || val == "0")
                            animator.ResetTrigger(name);
                        else
                            animator.SetTrigger(name);
                        return;
                    case AnimatorControllerParameterType.Bool:
                        animator.SetBool(name, bool.Parse(val));
                        return;
                    case AnimatorControllerParameterType.Int:
                        animator.SetInteger(name, int.Parse(val, CultureInfo.InvariantCulture));
                        return;
                    case AnimatorControllerParameterType.Float:
                        animator.SetFloat(name, float.Parse(val, CultureInfo.InvariantCulture));
                        return;
                }
            }

            throw new CliCommandException("not_found", $"Animator parameter '{name}' not found on '{animator.name}'.");
        }

        #endregion
    }
}
