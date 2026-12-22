using System;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace GameObjectOps
{
    public sealed class StageHost : IHierarchyHost
    {
        private readonly PrefabStage m_Stage;
        private readonly GameObject m_TargetNode;
        private int m_UndoGroup = -1;
        private bool m_TransactionOpen;

        public string KindName => "stage";
        public bool SupportsRollback => true;

        public StageHost(PrefabStage stage, GameObject targetNode)
        {
            m_Stage = stage ?? throw new ArgumentNullException(nameof(stage));
            m_TargetNode = targetNode != null ? targetNode : stage.prefabContentsRoot;
        }

        private void BeginTransaction(string label)
        {
            if (m_TransactionOpen)
                return;

            Undo.IncrementCurrentGroup();
            m_UndoGroup = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName(label ?? "GameObjectOps Stage Transaction");
            m_TransactionOpen = true;
        }

        public GameObject AcquireRoot(bool createIfMissing, string defaultRootName)
        {
            BeginTransaction("GameObjectOps Stage Op");
            return m_TargetNode != null ? m_TargetNode : m_Stage.prefabContentsRoot;
        }

        public GameObject CreateChild(GameObject parent, string name, PrimitiveType? primitive)
        {
            BeginTransaction("GameObjectOps Stage Create");
            var hostParent = parent != null ? parent : m_Stage.prefabContentsRoot;
            var go = primitive.HasValue
                ? GameObject.CreatePrimitive(primitive.Value)
                : new GameObject(name);
            go.name = name;
            Undo.RegisterCreatedObjectUndo(go, $"Create {name}");
            Undo.SetTransformParent(go.transform, hostParent.transform, worldPositionStays: false, $"Parent {name}");
            return go;
        }

        public Component AddComponent(GameObject target, Type componentType)
        {
            BeginTransaction("GameObjectOps Stage AddComponent");
            return Undo.AddComponent(target, componentType);
        }

        public void RecordMutation(Object target, string label)
        {
            BeginTransaction(label);
            Undo.RecordObject(target, label ?? "Stage Mutate");
        }

        public void SetParent(Transform child, Transform newParent, int siblingIndex)
        {
            BeginTransaction("GameObjectOps Stage Move");
            PrefabInstanceGuard.EnsureStructuralChangeAllowed(child.gameObject, "Move");
            var actualParent = newParent != null ? newParent : m_Stage.prefabContentsRoot.transform;
            Undo.SetTransformParent(child, actualParent, worldPositionStays: false, $"Move {child.name}");
            if (siblingIndex >= 0)
                child.SetSiblingIndex(siblingIndex);
        }

        public void DestroyObject(Object target)
        {
            BeginTransaction("GameObjectOps Stage Remove");
            if (ReferenceEquals(target, m_Stage.prefabContentsRoot))
                throw new InvalidOperationException("Cannot destroy the root GameObject of an open PrefabStage.");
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

            EditorSceneManager.MarkSceneDirty(m_Stage.scene);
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
