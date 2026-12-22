using System;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace GameObjectOps
{
    public sealed class PlayHost : IHierarchyHost
    {
        private readonly Scene m_Scene;
        private GameObject m_TargetRoot;

        public string KindName => "play";
        public bool SupportsRollback => false;
        internal Scene TargetScene => m_Scene;

        public PlayHost(GameObject targetRoot)
        {
            m_TargetRoot = targetRoot;
            m_Scene = targetRoot != null ? targetRoot.scene : SceneManager.GetActiveScene();
        }

        public PlayHost(Scene scene, GameObject targetRoot)
        {
            m_Scene = scene.IsValid() ? scene : SceneManager.GetActiveScene();
            m_TargetRoot = targetRoot;
        }

        public GameObject AcquireRoot(bool createIfMissing, string defaultRootName)
        {
            if (m_TargetRoot != null)
                return m_TargetRoot;

            if (!createIfMissing)
                return null;

            m_TargetRoot = new GameObject(string.IsNullOrWhiteSpace(defaultRootName) ? "RuntimeObject" : defaultRootName);
            if (m_Scene.IsValid() && m_TargetRoot.scene != m_Scene)
                SceneManager.MoveGameObjectToScene(m_TargetRoot, m_Scene);
            return m_TargetRoot;
        }

        public GameObject CreateChild(GameObject parent, string name, PrimitiveType? primitive)
        {
            var go = primitive.HasValue
                ? GameObject.CreatePrimitive(primitive.Value)
                : new GameObject(name);
            go.name = name;
            if (parent != null)
                go.transform.SetParent(parent.transform, worldPositionStays: false);
            else if (m_Scene.IsValid() && go.scene != m_Scene)
                SceneManager.MoveGameObjectToScene(go, m_Scene);
            return go;
        }

        public Component AddComponent(GameObject target, Type componentType)
        {
            return target.AddComponent(componentType);
        }

        public void RecordMutation(Object target, string label)
        {
            // PlayMode mutations apply directly to runtime memory without Undo recording.
        }

        public void SetParent(Transform child, Transform newParent, int siblingIndex)
        {
            child.SetParent(newParent, worldPositionStays: false);
            if (newParent == null && m_Scene.IsValid() && child.gameObject.scene != m_Scene)
                SceneManager.MoveGameObjectToScene(child.gameObject, m_Scene);
            if (siblingIndex >= 0)
                child.SetSiblingIndex(siblingIndex);
        }

        public void DestroyObject(Object target)
        {
            Object.DestroyImmediate(target);
        }

        public void Commit() { }

        public void Rollback()
        {
            // PlayMode host does not rollback; executed steps are reported in OpsApplyResult.
        }

        public void Dispose() { }
    }
}
