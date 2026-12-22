using System;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace GameObjectOps
{
    public sealed class LiveSceneHost : IHierarchyHost
    {
        private Scene m_Scene;
        private GameObject m_TargetRoot;
        private int m_UndoGroup = -1;
        private bool m_TransactionOpen;

        public string KindName => "scene";
        public bool SupportsRollback => true;
        internal Scene TargetScene => m_Scene;

        public LiveSceneHost(Scene scene, GameObject targetRoot)
        {
            m_Scene = scene.IsValid() ? scene : SceneManager.GetActiveScene();
            m_TargetRoot = targetRoot;
        }

        public void BeginTransaction(string undoName)
        {
            if (m_TransactionOpen)
                return;

            Undo.IncrementCurrentGroup();
            m_UndoGroup = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(undoName ?? "GameObjectOps Scene Transaction");
            m_TransactionOpen = true;
        }

        public GameObject AcquireRoot(bool createIfMissing, string defaultRootName)
        {
            BeginTransaction("GameObjectOps Scene Op");

            if (m_TargetRoot != null)
                return m_TargetRoot;

            if (!createIfMissing)
                return null; // Null represents scene root level when adding top-level GameObjects.

            var go = new GameObject(string.IsNullOrWhiteSpace(defaultRootName) ? "GameObject" : defaultRootName);
            if (m_Scene.IsValid() && go.scene != m_Scene)
                SceneManager.MoveGameObjectToScene(go, m_Scene);
            Undo.RegisterCreatedObjectUndo(go, "Create Root GameObject");
            m_TargetRoot = go;
            return m_TargetRoot;
        }

        public GameObject CreateChild(GameObject parent, string name, PrimitiveType? primitive)
        {
            BeginTransaction("GameObjectOps Create");
            var go = primitive.HasValue
                ? GameObject.CreatePrimitive(primitive.Value)
                : new GameObject(name);
            go.name = name;
            if (parent == null && m_Scene.IsValid() && go.scene != m_Scene)
                SceneManager.MoveGameObjectToScene(go, m_Scene);
            Undo.RegisterCreatedObjectUndo(go, $"Create {name}");
            if (parent != null)
                Undo.SetTransformParent(go.transform, parent.transform, worldPositionStays: false, $"Parent {name}");
            return go;
        }

        public Component AddComponent(GameObject target, Type componentType)
        {
            BeginTransaction("GameObjectOps AddComponent");
            return Undo.AddComponent(target, componentType);
        }

        public void RecordMutation(Object target, string label)
        {
            BeginTransaction(label);
            Undo.RecordObject(target, label ?? "Mutate Object");
        }

        public void SetParent(Transform child, Transform newParent, int siblingIndex)
        {
            BeginTransaction("GameObjectOps Move");
            PrefabInstanceGuard.EnsureStructuralChangeAllowed(child.gameObject, "Move");
            Undo.SetTransformParent(child, newParent, worldPositionStays: false, $"Move {child.name}");
            if (newParent == null && m_Scene.IsValid() && child.gameObject.scene != m_Scene)
                SceneManager.MoveGameObjectToScene(child.gameObject, m_Scene);
            if (siblingIndex >= 0)
                child.SetSiblingIndex(siblingIndex);
        }

        public void DestroyObject(Object target)
        {
            BeginTransaction("GameObjectOps Remove");
            if (target is GameObject go)
                PrefabInstanceGuard.EnsureStructuralChangeAllowed(go, "Remove");
            Undo.DestroyObjectImmediate(target);
        }

        public void Commit()
        {
            if (m_TransactionOpen && m_UndoGroup >= 0)
            {
                Undo.CollapseUndoOperations(m_UndoGroup);
                m_TransactionOpen = false;
            }

            if (m_Scene.IsValid())
                EditorSceneManager.MarkSceneDirty(m_Scene);
        }

        public void Rollback()
        {
            if (m_TransactionOpen && m_UndoGroup >= 0)
            {
                Undo.RevertAllDownToGroup(m_UndoGroup);
                m_TransactionOpen = false;
            }
        }

        public void Dispose()
        {
            if (m_TransactionOpen)
                Rollback();
        }
    }
}
