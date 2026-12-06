using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using CodeWalker.GameFiles;
using GTA5toMTA.Core.Config;
using GTA5toMTA.Core.Pipeline;
using MoonSharp.Interpreter;
using Xunit;

namespace GTA5toMTA.Tests
{
    /// <summary>
    /// Car Zone garage report: the converted buildings broke like street furniture, and the interior had no collision.
    /// </summary>
    public class MapStaticAndInteriorCollisionTests
    {
        [Fact]
        public void MapClientLua_MakesEveryObjectUnbreakableAndFrozen_AndDropsTheCopiedPhysics()
        {
            string row = "    { name = \"chunk1\", dff = \"c1.dff\", txd = \"c1.txd\", col = \"c1.col\", lod = \"c1_lod.dff\", x = 1, y = 2, z = 3, alpha = false },";
            string row2 = "    { name = \"door\", dff = \"d.dff\", txd = \"d.txd\", col = nil, lod = nil, x = 0, y = 0, z = 0, inst = { { 5, 5, 0, 90 }, { 6, 6, 0, 0 } }, alpha = false },";
            string lua = MtaResourceWriter.BuildClientLua(new[] { row, row2 }, Array.Empty<string>(), Array.Empty<string>(), new ConversionConfig());

            var script = new Script();
            // stub MTA client API, recording what the resource does
            script.DoString(@"
                calls = { breakable = {}, frozen = {}, physics = {}, objects = 0 }
                local nextId = 20000
                local nextEl = 0
                function engineRequestModel(t) nextId = nextId + 1; return nextId end
                function engineSetModelPhysicalPropertiesGroup(id, g) calls.physics[#calls.physics + 1] = { id, g }; return true end
                function engineLoadTXD(p) return {} end
                function engineImportTXD() return true end
                function engineLoadCOL(p) return {} end
                function engineReplaceCOL() return true end
                function engineLoadDFF(p) return {} end
                function engineReplaceModel() return true end
                function engineSetModelLODDistance() return true end
                function createObject(id, x, y, z, rx, ry, rz, lowLod) nextEl = nextEl + 1; calls.objects = calls.objects + 1; return { el = nextEl } end
                function setObjectBreakable(o, b) calls.breakable[o.el] = b; return true end
                function setElementFrozen(o, b) calls.frozen[o.el] = b; return true end
                function setElementCollisionsEnabled() return true end
                function setLowLODElement() return true end
                function addEventHandler(ev, root, fn) if ev == 'onClientResourceStart' then startFn = fn end end
                function getTime() return 12, 0 end
                function getCameraMatrix() return 0, 0, 0 end
                function setTimer() end
                function outputDebugString() end
                resourceRoot = {}
            ");
            script.DoString(lua);
            script.DoString("startFn()");

            var calls = script.Globals.Get("calls").Table;
            int objects = (int)calls.Get("objects").Number;
            Assert.Equal(4, objects);   // chunk HD + LOD, two door placements
            for (int el = 1; el <= objects; el++)
            {
                var breakable = calls.Get("breakable").Table.Get(el);
                Assert.Equal(MoonSharp.Interpreter.DataType.Boolean, breakable.Type);   // nil would mean setObjectBreakable was never called
                Assert.False(breakable.Boolean);
                Assert.True(calls.Get("frozen").Table.Get(el).Boolean);
            }
            var physics = calls.Get("physics").Table.Values.Select(v => v.Table).ToList();
            Assert.Equal(3, physics.Count);   // chunk HD, chunk LOD, door model
            Assert.All(physics, p => Assert.Equal(-1, p.Get(2).Number));
        }

        [Fact]
        public void MapClientLua_StillRunsWhenPhysicsGroupMinusOneIsRejected()
        {
            // MTA builds before 1.6.0 r22485 raise an error for -1: the pcall keeps the resource loading
            string row = "    { name = \"chunk1\", dff = \"c1.dff\", txd = nil, col = \"c1.col\", lod = nil, x = 1, y = 2, z = 3, alpha = false },";
            string lua = MtaResourceWriter.BuildClientLua(new[] { row }, Array.Empty<string>(), Array.Empty<string>(), new ConversionConfig());
            var script = new Script();
            script.DoString(@"
                made = 0
                function engineRequestModel() return 20001 end
                function engineSetModelPhysicalPropertiesGroup() error('bad group') end
                function engineLoadCOL() return {} end function engineReplaceCOL() end
                function engineLoadDFF() return {} end function engineReplaceModel() return true end
                function engineSetModelLODDistance() end
                function createObject() made = made + 1; return {} end
                function setObjectBreakable() end function setElementFrozen() end
                function setElementCollisionsEnabled() end
                function addEventHandler(ev, root, fn) if ev == 'onClientResourceStart' then startFn = fn end end
                function getTime() return 12, 0 end function getCameraMatrix() return 0, 0, 0 end
                function setTimer() end function outputDebugString() end
                resourceRoot = {}
            ");
            script.DoString(lua);
            script.DoString("startFn()");
            Assert.Equal(1, (int)script.Globals.Get("made").Number);
        }

        [Fact]
        public void InteriorYbn_NamedLikeTheMlo_IsPlacedWithTheMloInstance()
        {
            // a box YBN in interior space, named like the MLO archetype (GTA V's interior collision convention)
            string dir = Path.Combine(Path.GetTempPath(), "gta5tomta_mlocol_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            try
            {
                string ybnPath = Path.Combine(dir, "test_garage_col.ybn");
                File.WriteAllBytes(ybnPath, TestFixtures.CreateSampleYbnRsc7());
                var probe = new YbnFile(); probe.Load(File.ReadAllBytes(ybnPath));
                var local = GTA5toMTA.Core.Collision.ColConverter.CollectPrimitives(probe.Bounds, Matrix4x4.Identity).ComputeBounds();

                var mlo = new YmapMapMerger.ParsedYmapEntity
                {
                    ArchetypeName = "test_garage_col",
                    ArchetypeHash = JenkHash.GenHash("test_garage_col"),
                    Position = new Vector3(-577.1f, -928.8f, 26.96f),
                    IsMlo = true
                };
                var child = new YmapMapMerger.ParsedYmapEntity { ArchetypeName = "shell", Position = mlo.Position, MloParent = mlo };
                var placed = new List<YmapMapMerger.PlacedEntity> { new YmapMapMerger.PlacedEntity { Entity = child } };
                var logs = new List<string>();

                var set = YmapMapMerger.LoadMapCollision(new List<string> { ybnPath }, placed, logs);
                Assert.NotNull(set);
                var b = set.ComputeBounds();
                Assert.Equal(local.Min + mlo.Position, b.Min);
                Assert.Equal(local.Max + mlo.Position, b.Max);
                Assert.Contains(logs, l => l.Contains("interior collision of MLO 'test_garage_col'"));

                // without an MLO of that name the same local-space YBN is not used (it lies far from the map)
                var noMlo = new List<YmapMapMerger.PlacedEntity> { new YmapMapMerger.PlacedEntity { Entity = new YmapMapMerger.ParsedYmapEntity { ArchetypeName = "shell", Position = mlo.Position } } };
                var logs2 = new List<string>();
                Assert.Null(YmapMapMerger.LoadMapCollision(new List<string> { ybnPath }, noMlo, logs2));
                Assert.Contains(logs2, l => l.Contains("not where the map is"));
            }
            finally
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
    }
}
