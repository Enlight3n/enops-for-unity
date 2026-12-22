using System;
using System.IO;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace GameObjectOps
{
    public sealed class PrefabAssetHost : IHierarchyHost
    {
        private readonly string m_AssetPath;
        private readonly string m_BasePrefabPath;
        private GameObject m_LoadedRoot;
        private bool m_CreatedFromScratch;
        private bool m_Disposed;

        public string KindName => "prefab";
        public bool SupportsRollback => true;

        public PrefabAssetHost(string assetPath, string basePrefabPath = null)
        {
            m_AssetPath = (assetPath ?? string.Empty).Replace('\\', '/');
            m_BasePrefabPath = !string.IsNullOrWhiteSpace(basePrefabPath)
                ? TargetUri.Parse(basePrefabPath).Path.Replace('\\', '/')
                : null;
        }

        public GameObject AcquireRoot(bool createIfMissing, string defaultRootName)
        {
            if (m_LoadedRoot != null)
                return m_LoadedRoot;

            var projectRoot = Path.GetDirectoryName(Application.dataPath) ?? string.Empty;
            var fullPath = Path.GetFullPath(Path.Combine(projectRoot, m_AssetPath));

            if (File.Exists(fullPath) && string.IsNullOrEmpty(m_BasePrefabPath))
            {
                ObjectResolver.EnsureAssetFreshOnDemand(m_AssetPath);
                m_LoadedRoot = PrefabUtility.LoadPrefabContents(m_AssetPath);
                m_CreatedFromScratch = false;
                return m_LoadedRoot;
            }

            if (!createIfMissing)
                throw new FileNotFoundException($"Prefab asset not found at '{m_AssetPath}'.");

            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            var rootName = !string.IsNullOrWhiteSpace(defaultRootName)
                ? defaultRootName
                : Path.GetFileNameWithoutExtension(m_AssetPath);

            if (!string.IsNullOrEmpty(m_BasePrefabPath))
            {
                ObjectResolver.EnsureAssetFreshOnDemand(m_BasePrefabPath);
                var baseAsset = AssetDatabase.LoadAssetAtPath<GameObject>(m_BasePrefabPath);
                if (baseAsset == null)
                    throw new FileNotFoundException($"Base Prefab for Variant not found at '{m_BasePrefabPath}'.");
                m_LoadedRoot = (GameObject)PrefabUtility.InstantiatePrefab(baseAsset);
                m_LoadedRoot.name = rootName;
            }
            else
            {
                m_LoadedRoot = new GameObject(rootName);
            }

            m_CreatedFromScratch = true;
            return m_LoadedRoot;
        }

        public GameObject CreateChild(GameObject parent, string name, PrimitiveType? primitive)
        {
            var go = primitive.HasValue
                ? GameObject.CreatePrimitive(primitive.Value)
                : new GameObject(name);
            go.name = name;
            if (parent != null)
                go.transform.SetParent(parent.transform, worldPositionStays: false);
            return go;
        }

        public Component AddComponent(GameObject target, Type componentType)
        {
            return target.AddComponent(componentType);
        }

        public void RecordMutation(Object target, string label)
        {
            // Isolated preview root needs no Undo stack entry.
        }

        public void SetParent(Transform child, Transform newParent, int siblingIndex)
        {
            PrefabInstanceGuard.EnsureStructuralChangeAllowed(child.gameObject, "Move");
            child.SetParent(newParent, worldPositionStays: false);
            if (siblingIndex >= 0)
                child.SetSiblingIndex(siblingIndex);
        }

        public void DestroyObject(Object target)
        {
            if (target is GameObject go)
                PrefabInstanceGuard.EnsureStructuralChangeAllowed(go, "Remove");
            Object.DestroyImmediate(target);
        }

        public void Commit()
        {
            if (m_LoadedRoot == null)
                return;

            PrefabUtility.SaveAsPrefabAsset(m_LoadedRoot, m_AssetPath, out var success);
            CleanupRoot();
            if (!success)
                throw new InvalidOperationException($"Failed to save Prefab asset at '{m_AssetPath}'.");
        }

        public void Rollback()
        {
            CleanupRoot();
        }

        public void Dispose()
        {
            if (!m_Disposed)
            {
                m_Disposed = true;
                CleanupRoot();
            }
        }

        private void CleanupRoot()
        {
            if (m_LoadedRoot == null)
                return;

            if (m_CreatedFromScratch)
                Object.DestroyImmediate(m_LoadedRoot);
            else
                PrefabUtility.UnloadPrefabContents(m_LoadedRoot);

            m_LoadedRoot = null;
        }
    }
}
