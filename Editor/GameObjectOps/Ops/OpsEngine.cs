using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace GameObjectOps
{
    public sealed class OpsOptions
    {
        public bool DryRun { get; set; }
    }

    public sealed class OpsApplyResult
    {
        public string HostKind { get; set; }
        public bool SupportsRollback { get; set; }
        public bool RolledBack { get; set; }
        public string Target { get; set; }
        public List<string> ExecutedSteps { get; set; } = new List<string>();
    }

    public static class OpsEngine
    {
        public static OpsApplyResult Apply(TargetUri uri, string xml, OpsOptions options = null)
        {
            options = options ?? new OpsOptions();
            var doc = OpsXmlParser.Parse(xml);

            if (options.DryRun)
            {
                return new OpsApplyResult
                {
                    HostKind = uri.Kind.ToString().ToLowerInvariant(),
                    SupportsRollback = uri.Kind != TargetKind.Play,
                    Target = uri.Raw,
                    ExecutedSteps = new List<string> { $"Validated XML ({doc.Mode}) dry-run" }
                };
            }

            IHierarchyHost host = null;
            UnityEngine.GameObject contextRoot = null;

            if (doc.Mode == OpsDocumentMode.Create && uri.Kind == TargetKind.Asset)
            {
                host = new PrefabAssetHost(uri.Path, doc.BasePrefab);
                var defaultName = doc.CreateNodes.Count > 0 ? doc.CreateNodes[0].Name : null;
                contextRoot = host.AcquireRoot(createIfMissing: true, defaultRootName: defaultName);
            }
            else
            {
                ResolvedTarget resolved;
                try
                {
                    resolved = ObjectResolver.Resolve(uri);
                    host = resolved.Host;
                    contextRoot = resolved.GameObject;
                }
                catch (KeyNotFoundException) when (doc.Mode == OpsDocumentMode.Create && uri.Kind == TargetKind.Scene)
                {
                    host = new LiveSceneHost(SceneManager.GetActiveScene(), null);
                    contextRoot = null;
                }

                if (host == null)
                    throw new InvalidOperationException($"Target '{uri.Raw}' does not support hierarchy operations.");

                var acquiredRoot = host.AcquireRoot(createIfMissing: false, defaultRootName: null);
                if (host is PrefabAssetHost)
                {
                    contextRoot = string.IsNullOrEmpty(uri.SubPath)
                        ? acquiredRoot
                        : (ObjectResolver.FindHierarchyChild(acquiredRoot.transform, uri.SubPath)?.gameObject
                           ?? throw new KeyNotFoundException($"Child '{uri.SubPath}' not found inside prefab '{uri.Path}'."));
                }
            }

            var result = new OpsApplyResult
            {
                HostKind = host.KindName,
                SupportsRollback = host.SupportsRollback,
                Target = uri.Raw
            };

            try
            {
                var steps = OpsExecutor.Execute(doc, host, contextRoot);
                result.ExecutedSteps.AddRange(steps);
                host.Commit();
                return result;
            }
            catch
            {
                if (host.SupportsRollback)
                {
                    host.Rollback();
                    result.RolledBack = true;
                }

                throw;
            }
            finally
            {
                // Dispose ensures uncommitted transactions rollback safely.
                host.Dispose();
            }
        }

        public static GameObject InstantiateXml(string xml, Transform parent = null, bool registerUndo = false)
        {
            var doc = OpsXmlParser.Parse(xml);
            if (doc.Mode != OpsDocumentMode.Create)
                throw new FormatException("InstantiateXml requires a <Create> XML document.");

            var parentGo = parent != null ? parent.gameObject : null;
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            IHierarchyHost host;
            if (Application.isPlaying)
                host = new PlayHost(parentGo);
            else if (stage != null && parentGo != null && parentGo.scene == stage.scene)
                host = new StageHost(stage, parentGo);
            else
                host = new LiveSceneHost(parentGo != null && parentGo.scene.IsValid() ? parentGo.scene : SceneManager.GetActiveScene(), parentGo);

            try
            {
                host.AcquireRoot(createIfMissing: false, defaultRootName: null);
                OpsExecutor.Execute(doc, host, parentGo, out var createdRoot);
                host.Commit();
                return createdRoot;
            }
            catch
            {
                if (host.SupportsRollback)
                    host.Rollback();
                throw;
            }
            finally
            {
                host.Dispose();
            }
        }

        public static GameObject InstantiateFile(string xmlFilePath, Transform parent = null, bool registerUndo = false)
        {
            if (string.IsNullOrWhiteSpace(xmlFilePath))
                throw new ArgumentException("XML file path cannot be empty.", nameof(xmlFilePath));
            if (!File.Exists(xmlFilePath))
                throw new FileNotFoundException($"XML file not found: '{xmlFilePath}'.", xmlFilePath);

            return InstantiateXml(File.ReadAllText(xmlFilePath), parent, registerUndo);
        }

        public static OpsApplyResult Set(TargetUri uri, Dictionary<string, string> properties, OpsOptions options = null)
        {
            options = options ?? new OpsOptions();
            if (properties == null || properties.Count == 0)
                throw new ArgumentException("At least one key=value property is required.");

            // Prefab asset single-line mutation routes through PrefabAssetHost isolation + SaveAsPrefabAsset.
            if (uri.Kind == TargetKind.Asset && uri.Path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
            {
                var host = new PrefabAssetHost(uri.Path);
                try
                {
                    var root = host.AcquireRoot(createIfMissing: false, defaultRootName: null);
                    var targetGo = string.IsNullOrEmpty(uri.SubPath)
                        ? root
                        : (ObjectResolver.FindHierarchyChild(root.transform, uri.SubPath)?.gameObject
                           ?? throw new KeyNotFoundException($"Child '{uri.SubPath}' not found inside prefab '{uri.Path}'."));

                    if (!string.IsNullOrEmpty(uri.ComponentSpec))
                    {
                        var comp = ObjectResolver.ResolveComponentOnGameObject(targetGo, uri.ComponentSpec);
                        SerializedWriter.SetMany(comp, properties);
                    }
                    else
                    {
                        OpsExecutor.ApplyGameObjectKeyValues(targetGo, properties, host);
                    }

                    if (!options.DryRun)
                        host.Commit();
                    else
                        host.Rollback();

                    return new OpsApplyResult
                    {
                        HostKind = "prefab",
                        SupportsRollback = true,
                        Target = uri.Raw,
                        ExecutedSteps = new List<string> { $"{(options.DryRun ? "[dry-run] " : "")}Set {properties.Count} property(s) on '{uri.Raw}'" }
                    };
                }
                catch
                {
                    host.Rollback();
                    throw;
                }
                finally
                {
                    host.Dispose();
                }
            }

            var resolved = ObjectResolver.Resolve(uri);

            // Importer & ProjectSettings snapshot-backed atomic mutation.
            if (resolved.Kind == TargetKind.Importer || resolved.Kind == TargetKind.Settings || resolved.Host == null)
            {
                var obj = resolved.Target ?? throw new KeyNotFoundException($"Target '{uri.Raw}' resolved to null.");
                var snapshot = SerializedWriter.CaptureSnapshotJson(obj);
                try
                {
                    SerializedWriter.SetMany(obj, properties);

                    if (options.DryRun)
                    {
                        SerializedWriter.RestoreSnapshotJson(obj, snapshot);
                    }
                    else if (obj is AssetImporter importer)
                    {
                        importer.SaveAndReimport();
                    }
                    else
                    {
                        AssetDatabase.SaveAssetIfDirty(obj);
                    }

                    return new OpsApplyResult
                    {
                        HostKind = resolved.Kind.ToString().ToLowerInvariant(),
                        SupportsRollback = true,
                        Target = uri.Raw,
                        ExecutedSteps = new List<string> { $"{(options.DryRun ? "[dry-run] " : "")}Set {properties.Count} property(s) on '{uri.Raw}'" }
                    };
                }
                catch
                {
                    SerializedWriter.RestoreSnapshotJson(obj, snapshot);
                    throw;
                }
            }

            // Live Scene, PrefabStage, or PlayMode GameObject / Component mutation.
            var hierarchyHost = resolved.Host;
            try
            {
                hierarchyHost.AcquireRoot(createIfMissing: false, defaultRootName: null);
                if (!string.IsNullOrEmpty(uri.ComponentSpec) && resolved.Target is Component compTarget)
                {
                    hierarchyHost.RecordMutation(compTarget, $"Set {compTarget.GetType().Name}");
                    SerializedWriter.SetMany(compTarget, properties);
                }
                else if (resolved.GameObject != null)
                {
                    OpsExecutor.ApplyGameObjectKeyValues(resolved.GameObject, properties, hierarchyHost);
                }
                else
                {
                    hierarchyHost.RecordMutation(resolved.Target, $"Set {resolved.Target.GetType().Name}");
                    SerializedWriter.SetMany(resolved.Target, properties);
                }

                if (options.DryRun)
                {
                    if (hierarchyHost.SupportsRollback)
                        hierarchyHost.Rollback();
                }
                else
                {
                    hierarchyHost.Commit();
                }

                return new OpsApplyResult
                {
                    HostKind = hierarchyHost.KindName,
                    SupportsRollback = hierarchyHost.SupportsRollback,
                    Target = uri.Raw,
                    ExecutedSteps = new List<string> { $"{(options.DryRun ? "[dry-run] " : "")}Set {properties.Count} property(s) on '{uri.Raw}'" }
                };
            }
            catch
            {
                if (hierarchyHost.SupportsRollback)
                    hierarchyHost.Rollback();
                throw;
            }
            finally
            {
                hierarchyHost.Dispose();
            }
        }

        public static object GetSchema(string typeName = null)
        {
            if (!string.IsNullOrWhiteSpace(typeName))
                return ExportTypeSchema(typeName);
            return new
            {
                modes = new[] { "Create", "Patch" },
                patchOps = new[] { "Add", "Set", "Remove", "Move", "Rename" },
                hosts = new object[]
                {
                    new { kind = "prefab", rollback = "isolated_preview_discard", commit = "SaveAsPrefabAsset" },
                    new { kind = "scene", rollback = "UndoGroup_RevertAllDownToGroup", commit = "MarkSceneDirty" },
                    new { kind = "stage", rollback = "UndoGroup_RevertAllDownToGroup", commit = "MarkStageDirty" },
                    new { kind = "play", rollback = "none_reports_partial_steps", commit = "memory_only" },
                    new { kind = "importer_settings", rollback = "pre_snapshot_json_restore", commit = "SaveAndReimport_or_SaveAsset" }
                }
            };
        }

        private static object ExportTypeSchema(string typeName)
        {
            var type = TypeCacheRegistry.ResolveComponentType(typeName) ?? TypeCacheRegistry.ResolveType(typeName);
            if (type == null)
                throw new KeyNotFoundException($"Type '{typeName}' not found.");

            GameObject tempGo = null;
            UnityEngine.Object tempObj = null;
            var fields = new List<object>();

            try
            {
                if (typeof(Component).IsAssignableFrom(type) && !type.IsAbstract && type != typeof(Transform))
                {
                    tempGo = new GameObject("__OpsSchemaProbe__") { hideFlags = HideFlags.HideAndDontSave };
                    tempObj = type == typeof(RectTransform) ? tempGo.AddComponent<RectTransform>() : tempGo.AddComponent(type);
                }
                else if (typeof(ScriptableObject).IsAssignableFrom(type) && !type.IsAbstract)
                {
                    tempObj = ScriptableObject.CreateInstance(type);
                    tempObj.hideFlags = HideFlags.HideAndDontSave;
                }

                if (tempObj != null)
                {
                    var so = new SerializedObject(tempObj);
                    var iter = so.GetIterator();
                    bool enterChildren = true;
                    while (iter.NextVisible(enterChildren))
                    {
                        enterChildren = false;
                        if (iter.propertyPath == "m_Script")
                            continue;
                        fields.Add(new
                        {
                            path = iter.propertyPath,
                            type = iter.propertyType.ToString(),
                            enums = iter.propertyType == SerializedPropertyType.Enum ? iter.enumNames : null
                        });
                    }
                }
                else
                {
                    foreach (var pi in type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
                    {
                        if (pi.CanRead && pi.CanWrite && pi.GetIndexParameters().Length == 0)
                        {
                            fields.Add(new
                            {
                                path = pi.Name,
                                type = pi.PropertyType.Name,
                                enums = pi.PropertyType.IsEnum ? Enum.GetNames(pi.PropertyType) : null
                            });
                        }
                    }
                }
            }
            finally
            {
                if (tempGo != null)
                    UnityEngine.Object.DestroyImmediate(tempGo);
                else if (tempObj != null)
                    UnityEngine.Object.DestroyImmediate(tempObj);
            }

            return new
            {
                type = type.FullName,
                fieldCount = fields.Count,
                fields
            };
        }
    }
}
