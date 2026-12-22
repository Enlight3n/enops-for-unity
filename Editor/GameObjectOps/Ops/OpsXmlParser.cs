using System;
using System.Globalization;
using System.Xml.Linq;

namespace GameObjectOps
{
    public static class OpsXmlParser
    {
        public static OpsDocument Parse(string xml)
        {
            if (string.IsNullOrWhiteSpace(xml))
                throw new ArgumentException("XML payload is empty.");

            var doc = XDocument.Parse(xml.TrimStart('\uFEFF'));
            var root = doc.Root ?? throw new FormatException("XML has no root element.");
            var rootName = root.Name.LocalName;

            if (string.Equals(rootName, "Create", StringComparison.OrdinalIgnoreCase))
            {
                var result = new OpsDocument
                {
                    Mode = OpsDocumentMode.Create,
                    BasePrefab = Attr(root, "base")
                };
                foreach (var child in root.Elements())
                    result.CreateNodes.Add(ParseNodeElement(child));
                if (result.CreateNodes.Count == 0 && string.IsNullOrWhiteSpace(result.BasePrefab))
                    throw new FormatException("<Create> must contain at least one <Node> or <Use> element (or a 'base' prefab attribute).");
                return result;
            }

            if (string.Equals(rootName, "Patch", StringComparison.OrdinalIgnoreCase))
            {
                var result = new OpsDocument { Mode = OpsDocumentMode.Patch };
                foreach (var opElem in root.Elements())
                    result.PatchOps.Add(ParsePatchElement(opElem));
                return result;
            }

            throw new FormatException($"Root XML element must be <Create> or <Patch>, got <{rootName}>.");
        }

        private static OpsNodeSpec ParseNodeElement(XElement elem)
        {
            var tag = elem.Name.LocalName;
            bool isUse = string.Equals(tag, "Use", StringComparison.OrdinalIgnoreCase);
            if (!isUse && !string.Equals(tag, "Node", StringComparison.OrdinalIgnoreCase))
                throw new FormatException($"Expected <Node> or <Use>, got <{tag}>.");

            var spec = new OpsNodeSpec
            {
                IsPrefabUse = isUse,
                PrefabPath = Attr(elem, "prefab"),
                FromTemplate = Attr(elem, "from"),
                Id = Attr(elem, "id"),
                Name = Attr(elem, "name"),
                Primitive = Attr(elem, "primitive"),
                Tag = Attr(elem, "tag"),
                Layer = Attr(elem, "layer"),
                Pos = Attr(elem, "pos"),
                Rot = Attr(elem, "rot") ?? Attr(elem, "euler"),
                Scale = Attr(elem, "scale"),
                Anchor = Attr(elem, "anchor") ?? Attr(elem, "preset"),
                Size = Attr(elem, "size"),
                Width = Attr(elem, "width"),
                Height = Attr(elem, "height"),
                Padding = Attr(elem, "padding"),
                Pivot = Attr(elem, "pivot")
            };

            var activeStr = Attr(elem, "active");
            if (!string.IsNullOrEmpty(activeStr) && bool.TryParse(activeStr, out var activeVal))
                spec.Active = activeVal;

            if (isUse && string.IsNullOrWhiteSpace(spec.PrefabPath))
                throw new FormatException("<Use> requires a 'prefab' attribute.");

            foreach (var child in elem.Elements())
            {
                var childName = child.Name.LocalName;
                if (string.Equals(childName, "Node", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(childName, "Use", StringComparison.OrdinalIgnoreCase))
                {
                    spec.Children.Add(ParseNodeElement(child));
                }
                else
                {
                    spec.Components.Add(ParseComponentElement(child));
                }
            }

            return spec;
        }

        private static OpsComponentSpec ParseComponentElement(XElement elem)
        {
            var tag = elem.Name.LocalName;
            bool genericTag = string.Equals(tag, "Component", StringComparison.OrdinalIgnoreCase);
            var typeName = genericTag ? Attr(elem, "type") : tag;
            if (string.IsNullOrWhiteSpace(typeName))
                throw new FormatException("<Component> requires a 'type' attribute.");

            var comp = new OpsComponentSpec { TypeName = typeName };
            foreach (var attr in elem.Attributes())
            {
                var attrName = attr.Name.LocalName;
                if (genericTag && string.Equals(attrName, "type", StringComparison.OrdinalIgnoreCase))
                    continue;
                comp.Properties[attrName] = attr.Value;
            }

            foreach (var child in elem.Elements())
            {
                if (string.Equals(child.Name.LocalName, "Prop", StringComparison.OrdinalIgnoreCase))
                {
                    var pName = Attr(child, "name");
                    if (!string.IsNullOrWhiteSpace(pName))
                        comp.Properties[pName] = Attr(child, "value") ?? child.Value;
                }
                else
                {
                    comp.NestedFields.Add(ParseNestedElement(child));
                }
            }

            return comp;
        }

        private static OpsNestedElement ParseNestedElement(XElement elem)
        {
            var nested = new OpsNestedElement
            {
                Name = elem.Name.LocalName,
                TextValue = !elem.HasElements ? elem.Value : null
            };

            foreach (var attr in elem.Attributes())
                nested.Attributes[attr.Name.LocalName] = attr.Value;

            foreach (var child in elem.Elements())
                nested.Children.Add(ParseNestedElement(child));

            return nested;
        }

        private static OpsPatchOp ParsePatchElement(XElement elem)
        {
            var tag = elem.Name.LocalName;
            var op = new OpsPatchOp { Target = Attr(elem, "target") ?? "." };

            if (string.Equals(tag, "Add", StringComparison.OrdinalIgnoreCase))
            {
                op.Kind = PatchOpKind.Add;
                foreach (var child in elem.Elements())
                {
                    var cn = child.Name.LocalName;
                    if (string.Equals(cn, "Node", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(cn, "Use", StringComparison.OrdinalIgnoreCase))
                        op.AddedNodes.Add(ParseNodeElement(child));
                    else
                        op.AddedComponents.Add(ParseComponentElement(child));
                }

                return op;
            }

            if (string.Equals(tag, "Set", StringComparison.OrdinalIgnoreCase))
            {
                op.Kind = PatchOpKind.Set;
                foreach (var attr in elem.Attributes())
                {
                    if (string.Equals(attr.Name.LocalName, "target", StringComparison.OrdinalIgnoreCase))
                        continue;
                    op.Properties[attr.Name.LocalName] = attr.Value;
                }

                foreach (var propElem in elem.Elements("Prop"))
                {
                    var pName = Attr(propElem, "name");
                    if (!string.IsNullOrWhiteSpace(pName))
                        op.Properties[pName] = Attr(propElem, "value") ?? propElem.Value;
                }

                return op;
            }

            if (string.Equals(tag, "Remove", StringComparison.OrdinalIgnoreCase))
            {
                op.Kind = PatchOpKind.Remove;
                return op;
            }

            if (string.Equals(tag, "Move", StringComparison.OrdinalIgnoreCase))
            {
                op.Kind = PatchOpKind.Move;
                op.NewParent = Attr(elem, "parent") ?? ".";
                var idxStr = Attr(elem, "index");
                if (!string.IsNullOrEmpty(idxStr) && int.TryParse(idxStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
                    op.SiblingIndex = idx;
                return op;
            }

            if (string.Equals(tag, "Rename", StringComparison.OrdinalIgnoreCase))
            {
                op.Kind = PatchOpKind.Rename;
                op.NewName = Attr(elem, "name");
                if (string.IsNullOrWhiteSpace(op.NewName))
                    throw new FormatException("<Rename> requires a non-empty 'name' attribute.");
                return op;
            }

            throw new FormatException($"Unknown <Patch> operation <{tag}>. Expected Add, Set, Remove, Move, or Rename.");
        }

        private static string Attr(XElement elem, string localName)
        {
            foreach (var a in elem.Attributes())
            {
                if (string.Equals(a.Name.LocalName, localName, StringComparison.OrdinalIgnoreCase))
                    return a.Value;
            }

            return null;
        }
    }
}
