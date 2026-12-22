using System.Collections.Generic;

namespace GameObjectOps
{
    public enum OpsDocumentMode
    {
        Create = 1,
        Patch = 2
    }

    public sealed class OpsDocument
    {
        public OpsDocumentMode Mode { get; set; }
        public string BasePrefab { get; set; }
        public List<OpsNodeSpec> CreateNodes { get; } = new List<OpsNodeSpec>();
        public List<OpsPatchOp> PatchOps { get; } = new List<OpsPatchOp>();
    }

    public sealed class OpsNestedElement
    {
        public string Name { get; set; }
        public string TextValue { get; set; }
        public Dictionary<string, string> Attributes { get; } = new Dictionary<string, string>();
        public List<OpsNestedElement> Children { get; } = new List<OpsNestedElement>();
    }

    public sealed class OpsComponentSpec
    {
        public string TypeName { get; set; }
        public Dictionary<string, string> Properties { get; } = new Dictionary<string, string>();
        public List<OpsNestedElement> NestedFields { get; } = new List<OpsNestedElement>();
    }

    public sealed class OpsNodeSpec
    {
        public bool IsPrefabUse { get; set; }
        public string PrefabPath { get; set; }
        public string FromTemplate { get; set; }
        public string Id { get; set; }
        public string Name { get; set; }
        public string Primitive { get; set; }
        public bool? Active { get; set; }
        public string Tag { get; set; }
        public string Layer { get; set; }
        public string Pos { get; set; }
        public string Rot { get; set; }
        public string Scale { get; set; }
        public string Anchor { get; set; }
        public string Size { get; set; }
        public string Width { get; set; }
        public string Height { get; set; }
        public string Padding { get; set; }
        public string Pivot { get; set; }
        public List<OpsComponentSpec> Components { get; } = new List<OpsComponentSpec>();
        public List<OpsNodeSpec> Children { get; } = new List<OpsNodeSpec>();
    }

    public enum PatchOpKind
    {
        Add = 1,
        Set = 2,
        Remove = 3,
        Move = 4,
        Rename = 5
    }

    public sealed class OpsPatchOp
    {
        public PatchOpKind Kind { get; set; }
        public string Target { get; set; }
        public string NewName { get; set; }
        public string NewParent { get; set; }
        public int SiblingIndex { get; set; } = -1;
        public Dictionary<string, string> Properties { get; } = new Dictionary<string, string>();
        public List<OpsNodeSpec> AddedNodes { get; } = new List<OpsNodeSpec>();
        public List<OpsComponentSpec> AddedComponents { get; } = new List<OpsComponentSpec>();
    }
}
