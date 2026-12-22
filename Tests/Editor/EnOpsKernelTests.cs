using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace EnOps.Tests
{
    public sealed class EnOpsKernelTests
    {
        [Test]
        public void Bootstrap_InitDurationAndEndpointExist()
        {
            Assert.IsTrue(CliBootstrap.BoundPort > 0, "Listener should bind a localhost TCP port.");
            Assert.IsTrue(File.Exists(EndpointFile.EndpointPath), "endpoint.json must exist.");
        }

        [Test]
        public void AtomicWriteText_ReplacesFileCleanly()
        {
            var tmpFile = Path.Combine(EndpointFile.CliDir, "test_atomic.json");
            EndpointFile.AtomicWriteText(tmpFile, "{\"a\":1}");
            EndpointFile.AtomicWriteText(tmpFile, "{\"a\":2}");
            Assert.AreEqual("{\"a\":2}", File.ReadAllText(tmpFile));
            File.Delete(tmpFile);
        }

        [Test]
        public async Task Registry_ExecutesOpsApplyAndOpsSetAcrossSceneTarget()
        {
            Assert.IsTrue(Registry.TryGet("ops apply", out var applyEntry));
            const string xml = "<Create><Node name='__CliTestObj__' pos='3,4,5'><Component type='BoxCollider' m_IsTrigger='true' /></Node></Create>";
            var applyReq = new WireRequest
            {
                Id = 1,
                Cmd = "ops apply",
                Args = JObject.FromObject(new { _ = new[] { "scene:/" }, xml })
            };

            var (res, _) = await Registry.InvokeThroughPipelineAsync(applyEntry, applyReq, default);
            Assert.IsTrue(res.Ok, res.Summary);

            var created = GameObject.Find("__CliTestObj__");
            Assert.IsNotNull(created);
            Assert.AreEqual(new Vector3(3f, 4f, 5f), created.transform.localPosition);
            var box = created.GetComponent<BoxCollider>();
            Assert.IsNotNull(box);
            Assert.IsTrue(box.isTrigger);

            Assert.IsTrue(Registry.TryGet("ops set", out var setEntry));
            var setReq = new WireRequest
            {
                Id = 2,
                Cmd = "ops set",
                Args = JObject.FromObject(new { _ = new[] { "scene:/__CliTestObj__#BoxCollider" }, __kv = new { m_IsTrigger = "false" } })
            };
            var (setRes, _) = await Registry.InvokeThroughPipelineAsync(setEntry, setReq, default);
            Assert.IsTrue(setRes.Ok, setRes.Summary);
            Assert.IsFalse(box.isTrigger);

            Object.DestroyImmediate(created);
        }

        [Test]
        public async Task StateCall_ZeroCompileReflectionInvokesStaticProperty()
        {
            Assert.IsTrue(Registry.TryGet("state get", out var getEntry));
            var req = new WireRequest
            {
                Id = 3,
                Cmd = "state get",
                Args = JObject.Parse("{\"_\":[\"UnityEngine.Application\",\"unityVersion\"]}")
            };

            var (res, _) = await Registry.InvokeThroughPipelineAsync(getEntry, req, default);
            Assert.IsTrue(res.Ok, res.Summary);
            StringAssert.Contains(Application.unityVersion, res.Summary);
        }

        [Test]
        public async Task BatchExecutor_PreflightRejectsBeforeExecutingStepOne()
        {
            var batch = new WireBatchRequest
            {
                Id = 10,
                Atomic = true,
                Steps = new List<WireBatchStep>
                {
                    new WireBatchStep
                    {
                        Label = "ops apply scene:/ create __PreflightNever__",
                        Cmd = "ops apply",
                        Args = JObject.FromObject(new { _ = new[] { "scene:/" }, xml = "<Create><Node name='__PreflightNever__' /></Create>" })
                    },
                    new WireBatchStep
                    {
                        Label = "bogus nonexistent",
                        Cmd = "bogus nonexistent",
                        Args = new JObject()
                    }
                }
            };

            var (res, _) = await BatchExecutor.ExecuteOnMainThreadAsync(batch, default);
            Assert.IsFalse(res.Ok);
            Assert.AreEqual("unknown_command", res.Code);
            Assert.IsNull(GameObject.Find("__PreflightNever__"), "Step 1 must NOT execute when Step 2 fails Phase 1 preflight.");
        }

        [Test]
        public async Task BatchExecutor_AtomicRollbackRevertsPriorSceneAndNewAssetOnMidBatchFailure()
        {
            const string tempMatPath = "Assets/__BatchAtomicRollbackTest__.mat";
            AssetDatabase.DeleteAsset(tempMatPath);

            var batch = new WireBatchRequest
            {
                Id = 11,
                Atomic = true,
                Steps = new List<WireBatchStep>
                {
                    new WireBatchStep
                    {
                        Label = "mat create tempMat",
                        Cmd = "mat create",
                        Args = JObject.FromObject(new { _ = new[] { tempMatPath, "Standard" }, __kv = new { _Color = "#FF2244" } })
                    },
                    new WireBatchStep
                    {
                        Label = "ops apply scene:/ __BatchRollbackNode__",
                        Cmd = "ops apply",
                        Args = JObject.FromObject(new { _ = new[] { "scene:/" }, xml = "<Create><Node name='__BatchRollbackNode__' pos='1,2,3' /></Create>" })
                    },
                    new WireBatchStep
                    {
                        Label = "ops set missing target",
                        Cmd = "ops set",
                        Args = JObject.FromObject(new { _ = new[] { "scene:/__DoesNotExist999__#Transform" }, __kv = new { m_LocalPosition = "0,0,0" } })
                    }
                }
            };

            var (res, _) = await BatchExecutor.ExecuteOnMainThreadAsync(batch, default);
            Assert.IsFalse(res.Ok);
            Assert.IsNull(GameObject.Find("__BatchRollbackNode__"), "Scene node from Step 2 must be reverted by outer UndoGroup.");
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<Material>(tempMatPath), "Newly created Material from Step 1 must be deleted on atomic rollback.");
        }
    }
}
