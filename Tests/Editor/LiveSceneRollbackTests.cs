using System;
using System.Collections.Generic;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace GameObjectOps.Tests
{
    public interface ITestPolyStrategy { }

    [Serializable]
    public sealed class RangePolyStrategy : ITestPolyStrategy
    {
        public float Range;
        public string Label;
    }

    public sealed class PolyHolderBehaviour : MonoBehaviour
    {
        [SerializeReference] public ITestPolyStrategy Primary;
        [SerializeReference] public List<ITestPolyStrategy> Items = new List<ITestPolyStrategy>();
    }

    public sealed class LiveSceneRollbackTests
    {
        private GameObject m_TestRoot;

        [SetUp]
        public void SetUp()
        {
            m_TestRoot = new GameObject("__OpsTestRoot__");
        }

        [TearDown]
        public void TearDown()
        {
            if (m_TestRoot != null)
                Object.DestroyImmediate(m_TestRoot);
        }

        [Test]
        public void ValueParser_ParsesVectorsColorsAndCurves()
        {
            Assert.IsTrue(ValueParser.TryParse(typeof(Vector3), "1.5,-2,4", out var v, out _));
            Assert.AreEqual(new Vector3(1.5f, -2f, 4f), (Vector3)v);

            Assert.IsTrue(ValueParser.TryParse(typeof(Color), "#FF8000", out var c, out _));
            Assert.AreEqual(1f, ((Color)c).r, 0.01f);

            Assert.IsTrue(ValueParser.TryParse(typeof(AnimationCurve), "0:0, 1:1", out var curve, out _));
            Assert.AreEqual(2, ((AnimationCurve)curve).length);
        }

        [Test]
        public void LiveScenePatch_AppliesHierarchyAndInternalReferences()
        {
            const string xml = @"
<Patch>
  <Add target='.'>
    <Node id='camHolder' name='CamHolder' pos='0,3,-10'>
      <Component type='Camera' fieldOfView='52' />
    </Node>
  </Add>
</Patch>";

            var uri = TargetUri.Parse("scene:/__OpsTestRoot__");
            var res = OpsEngine.Apply(uri, xml);

            Assert.IsFalse(res.RolledBack);
            var child = m_TestRoot.transform.Find("CamHolder");
            Assert.IsNotNull(child);
            Assert.AreEqual(new Vector3(0f, 3f, -10f), child.localPosition);
            var cam = child.GetComponent<Camera>();
            Assert.IsNotNull(cam);
            Assert.AreEqual(52f, cam.fieldOfView, 0.01f);
        }

        [Test]
        public void LiveScenePatch_RollsBackCompletelyOnMidTransactionFailure()
        {
            const string xml = @"
<Patch>
  <Add target='.'>
    <Node name='TempChildA' pos='1,2,3' />
  </Add>
  <Set target='TempChildA#Transform' NonExistentPropertyXYZ='999' />
</Patch>";

            var uri = TargetUri.Parse("scene:/__OpsTestRoot__");
            Assert.Throws<KeyNotFoundException>(() => OpsEngine.Apply(uri, xml));

            // Undo.RevertAllDownToGroup must leave zero leftover children on __OpsTestRoot__.
            Assert.AreEqual(0, m_TestRoot.transform.childCount);
        }

        [Test]
        public void SerializeReference_PopulatesPolymorphicSingleAndListFields()
        {
            const string xml = @"
<Patch>
  <Add target='.'>
    <Component type='GameObjectOps.Tests.PolyHolderBehaviour'>
      <Primary refType='GameObjectOps.Tests.RangePolyStrategy' Range='27.5' Label='Alpha' />
      <Items>
        <Item refType='GameObjectOps.Tests.RangePolyStrategy' Range='12' Label='First' />
        <Item refType='GameObjectOps.Tests.RangePolyStrategy' Range='48' Label='Second' />
      </Items>
    </Component>
  </Add>
</Patch>";

            OpsEngine.Apply(TargetUri.Parse("scene:/__OpsTestRoot__"), xml);
            var holder = m_TestRoot.GetComponent<PolyHolderBehaviour>();
            Assert.IsNotNull(holder);
            var primary = holder.Primary as RangePolyStrategy;
            Assert.IsNotNull(primary);
            Assert.AreEqual(27.5f, primary.Range, 0.01f);
            Assert.AreEqual("Alpha", primary.Label);
            Assert.AreEqual(2, holder.Items.Count);
            Assert.AreEqual(48f, ((RangePolyStrategy)holder.Items[1]).Range, 0.01f);
            Assert.AreEqual("Second", ((RangePolyStrategy)holder.Items[1]).Label);
        }
    }
}
