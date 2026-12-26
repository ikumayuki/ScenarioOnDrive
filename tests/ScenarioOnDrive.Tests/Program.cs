using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ScenarioOnDrive.Core.Cache;
using ScenarioOnDrive.Core.Drive;
using ScenarioOnDrive.Core.Index;
using ScenarioOnDrive.Core.Ipc;
using ScenarioOnDrive.Core.Parser;
using ScenarioOnDrive.Core.Paths;
using ScenarioOnDrive.Core.Security;
using ScenarioOnDrive.Core.Storage;
using ScenarioOnDrive.Core.Sync;
using ScenarioOnDrive.Core.Text;

namespace ScenarioOnDrive.Tests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static async Task<int> Main()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

            var tests = new List<Tuple<string, Func<Task>>>
            {
                SyncTest("EncodingDetector_BomAndHeadersAndFallback", TestEncodingDetector),
                SyncTest("PathNormalizer_NormalizeResolveAndTraversal", TestPathNormalizer),
                SyncTest("DriveIndex_DuplicatesShortcutsAndCycles", TestDriveIndex),
                SyncTest("BveReferenceParser_AllFormatsAndXxeGuard", TestBveReferenceParser),
                AsyncTest("DependencyResolver_FullGraphArchAndGuards", TestDependencyResolver),
                AsyncTest("DependencyResolver_CircularIncludeTerminates", TestCircularInclude),
                AsyncTest("DependencyResolver_ParallelModelsProgressAndBudget", TestDependencyResolverParallelAndBudget),
                AsyncTest("DependencyResolver_MotorNoiseApostrophesAndSharedMapVars", TestMotorNoiseApostrophesAndSharedMapVars),
                AsyncTest("ParserAndResolver_ModelEncodingNfcAndPluginSubfolder", TestModelEncodingNfcAndPluginSubfolder),
                SyncTest("DllInspector_TrustNewAndModified", TestDllInspector),
                SyncTest("SessionCacheManager_IsolationPendingDeleteAndLru", TestSessionCacheManager),
                SyncTest("DriveUrlParser_ExtractsIds", TestDriveUrlParser),
                AsyncTest("GoogleOAuthClient_PkceTokenReuseAndInvalidGrant", TestOAuthClient),
                AsyncTest("GoogleDriveApiClient_IndexChangesRetryAndErrors", TestDriveApiClient),
                AsyncTest("GoogleDriveApiClient_RecursiveMoveAnd410Fallback", TestDriveIncrementalRecursiveAnd410),
                AsyncTest("GoogleDriveApiClient_BulkIndexAndShortcuts", TestDriveBulkIndex),
                SyncTest("DriveIndexStore_BinaryRoundTripJsonFallbackAndBfs", TestDriveIndexBinaryStoreAndBfs),
                SyncTest("DriveIndex_ScaleSmoke100kEntries", TestDriveIndexScaleSmoke),
                AsyncTest("ScenarioFiltering_PrefixRulesHeaderAndRangeApis", TestScenarioFilteringAndHeaderVerification),
                AsyncTest("ScenarioSyncOrchestrator_EndToEndDeleteAndLearn", TestOrchestratorEndToEnd),
                SyncTest("HelperProtocol_ArgsAndJsonRoundTrip", TestHelperProtocol)
            };

            Console.WriteLine($"Running {tests.Count} test suites...");
            foreach (var test in tests)
            {
                try
                {
                    await test.Item2().ConfigureAwait(false);
                    _passed++;
                    Console.WriteLine($"  [PASS] {test.Item1}");
                }
                catch (Exception ex)
                {
                    _failed++;
                    Console.WriteLine($"  [FAIL] {test.Item1}: {ex.Message}");
                    Console.WriteLine(ex.StackTrace);
                }
            }

            Console.WriteLine($"Result: {_passed} passed, {_failed} failed.");
            return _failed == 0 ? 0 : 1;
        }

        private static Tuple<string, Func<Task>> SyncTest(string name, Action body)
        {
            return Tuple.Create<string, Func<Task>>(name, () => { body(); return Task.CompletedTask; });
        }

        private static Tuple<string, Func<Task>> AsyncTest(string name, Func<Task> body)
        {
            return Tuple.Create(name, body);
        }

        private static void AssertTrue(bool condition, string message)
        {
            if (!condition) throw new Exception("Assertion failed: " + message);
        }

        private static void AssertEqual<T>(T expected, T actual, string message)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new Exception($"Assertion failed ({message}): expected '{expected}', actual '{actual}'.");
            }
        }

        private static void AssertContainsPath(IEnumerable<string> paths, string expected, string message)
        {
            bool found = paths.Any(p => string.Equals(p, expected, StringComparison.OrdinalIgnoreCase));
            if (!found)
            {
                throw new Exception($"Assertion failed ({message}): '{expected}' not found in [{string.Join(", ", paths)}].");
            }
        }

        private static void AssertNotContainsPath(IEnumerable<string> paths, string forbidden, string message)
        {
            bool found = paths.Any(p => string.Equals(p, forbidden, StringComparison.OrdinalIgnoreCase));
            if (found)
            {
                throw new Exception($"Assertion failed ({message}): '{forbidden}' should NOT be present.");
            }
        }

        private static void TestEncodingDetector()
        {
            Encoding sjis = Encoding.GetEncoding(932);

            // UTF-8 BOM
            byte[] utf8Bom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("中央西線")).ToArray();
            var d1 = BveEncodingDetector.Decode(utf8Bom);
            AssertEqual("中央西線", d1.Text, "UTF-8 BOM text");
            AssertEqual("utf-8-bom", d1.EncodingName, "UTF-8 BOM name");

            // UTF-16 LE BOM
            byte[] utf16Le = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("名古屋")).ToArray();
            AssertEqual("名古屋", BveEncodingDetector.Decode(utf16Le).Text, "UTF-16 LE BOM");

            // UTF-16 BE BOM
            byte[] utf16Be = Encoding.BigEndianUnicode.GetPreamble().Concat(Encoding.BigEndianUnicode.GetBytes("塩尻")).ToArray();
            AssertEqual("塩尻", BveEncodingDetector.Decode(utf16Be).Text, "UTF-16 BE BOM");

            // Explicit :shift_jis header
            byte[] sjisHeader = sjis.GetBytes("BveTs Scenario 2.00:shift_jis\r\nTitle = 特急しなの\r\n");
            var d4 = BveEncodingDetector.Decode(sjisHeader);
            AssertTrue(d4.Text.Contains("特急しなの"), "Shift-JIS header decode");

            // Header omitted, invalid UTF-8 -> CP932 fallback
            byte[] rawSjis = sjis.GetBytes("Route = 路線\\マップ.txt");
            var d5 = BveEncodingDetector.Decode(rawSjis);
            AssertEqual("Route = 路線\\マップ.txt", d5.Text, "Shift-JIS fallback");
            AssertEqual("shift_jis", d5.EncodingName, "Shift-JIS fallback name");

            // Header omitted, valid UTF-8
            byte[] rawUtf8 = Encoding.UTF8.GetBytes("Route = 路線\\マップ.txt");
            var d6 = BveEncodingDetector.Decode(rawUtf8);
            AssertEqual("Route = 路線\\マップ.txt", d6.Text, "UTF-8 without header");
            AssertEqual("utf-8", d6.EncodingName, "UTF-8 name");
        }

        private static void TestPathNormalizer()
        {
            AssertEqual(@"A\B\C.txt", BvePathNormalizer.NormalizeRelativePath(@"A/./B//D/../C.txt"), "Normalize slashes and dots");
            AssertTrue(BvePathNormalizer.NormalizeRelativePath(@"..\..\evil.txt") == null, "Block root escape");
            AssertTrue(BvePathNormalizer.NormalizeRelativePath(@"C:\Windows\System32\cmd.exe") == null, "Block drive letter");
            AssertTrue(BvePathNormalizer.NormalizeRelativePath(@"\\server\share\a.txt") == null, "Block UNC");
            AssertTrue(BvePathNormalizer.NormalizeRelativePath(@"\rooted\a.txt") == null, "Block leading slash");

            string resolved;
            AssertTrue(BvePathNormalizer.TryResolveRelative(@"Scenarios\Line\Map.txt", @"..\Common\Str.txt", out resolved), "Relative resolve");
            AssertEqual(@"Scenarios\Common\Str.txt", resolved, "Resolved path");

            AssertTrue(!BvePathNormalizer.IsSubPathOf(@"foo\bar2\a.txt", @"foo\bar"), "IsSubPathOf boundary check");
            AssertTrue(BvePathNormalizer.IsSubPathOf(@"FOO\BAR\a.txt", @"foo\bar"), "IsSubPathOf case-insensitive");

            string tempRoot = Path.Combine(Path.GetTempPath(), "sod_norm_test");
            string mapped = BvePathNormalizer.MapToLocalPath(tempRoot, @"Line\Map.txt");
            AssertTrue(mapped.StartsWith(Path.GetFullPath(tempRoot), StringComparison.OrdinalIgnoreCase), "Mapped under root");

            bool threw = false;
            try { BvePathNormalizer.MapToLocalPath(tempRoot, @"..\escape.txt"); }
            catch (InvalidOperationException) { threw = true; }
            AssertTrue(threw, "MapToLocalPath blocks escape");

            AssertEqual("bad_name__", BvePathNormalizer.SanitizeSegmentForWindows("bad:name*?"), "Sanitize invalid chars");
            AssertTrue(BvePathNormalizer.IsLikelyMaxPathRisk(new string('a', 240)), "MAX_PATH warning at 240");
            AssertTrue(!BvePathNormalizer.IsLikelyMaxPathRisk(new string('a', 239)), "No MAX_PATH warning at 239");
        }

        private static void TestDriveIndex()
        {
            var data = new DriveIndexData
            {
                RootFolderId = "root",
                Entries = new List<DriveIndexEntry>
                {
                    new DriveIndexEntry { FileId = "old1", Name = "Map.txt", VirtualPath = @"Line\Map.txt", ModifiedTimeUtc = "2026-01-01T00:00:00Z" },
                    new DriveIndexEntry { FileId = "new1", Name = "Map.txt", VirtualPath = @"Line\map.txt", ModifiedTimeUtc = "2026-06-01T00:00:00Z" },
                    new DriveIndexEntry { FileId = "target", Name = "Real.png", VirtualPath = @"Shared\Real.png", Md5Checksum = "abc" },
                    new DriveIndexEntry { FileId = "link1", Name = "Alias.png", VirtualPath = @"Line\Alias.png", MimeType = DriveMimeTypes.Shortcut, ShortcutTargetId = "target" },
                    new DriveIndexEntry { FileId = "cycA", Name = "A.png", VirtualPath = @"Cycle\A.png", MimeType = DriveMimeTypes.Shortcut, ShortcutTargetId = "cycB" },
                    new DriveIndexEntry { FileId = "cycB", Name = "B.png", VirtualPath = @"Cycle\B.png", MimeType = DriveMimeTypes.Shortcut, ShortcutTargetId = "cycA" },
                    new DriveIndexEntry { FileId = "sc1", Name = "Run1.txt", VirtualPath = @"Run1.txt" },
                    new DriveIndexEntry { FileId = "sc2", Name = "Run2.csv", VirtualPath = @"Run2.csv" }
                }
            };

            var index = new DriveIndex(data);
            DriveIndexEntry map;
            AssertTrue(index.TryGetByPath(@"LINE\MAP.TXT", out map), "Case-insensitive lookup");
            AssertEqual("new1", map.FileId, "Newest duplicate wins");
            AssertEqual(1, index.DuplicateWarnings.Count, "Duplicate warning recorded");

            DriveIndexEntry link;
            AssertTrue(index.TryGetByPath(@"Line\Alias.png", out link), "Shortcut found");
            DriveIndexEntry resolved = index.ResolveShortcut(link);
            AssertEqual("target", resolved.FileId, "Shortcut resolves to target");

            DriveIndexEntry cyc;
            AssertTrue(index.TryGetByPath(@"Cycle\A.png", out cyc), "Cycle shortcut found");
            AssertTrue(index.ResolveShortcut(cyc) == null, "Circular shortcut returns null");

            AssertEqual(2, index.FindScenarioCandidates().Count, "Only .txt files as scenario candidates");

            var filterData = new DriveIndexData
            {
                Entries = new List<DriveIndexEntry>
                {
                    new DriveIndexEntry { FileId = "a", VirtualPath = @"Scenarios\Chuo\Run.txt", Name = "Run.txt" },
                    new DriveIndexEntry { FileId = "b", VirtualPath = @"Scenarios\Chuo\Map.txt", Name = "Map.txt" },
                    new DriveIndexEntry { FileId = "c", VirtualPath = @"Scenarios\Chuo\ReadMe.txt", Name = "ReadMe.txt" },
                    new DriveIndexEntry { FileId = "d", VirtualPath = @"Scenarios\Veh\Ats\detailmodules.txt", Name = "detailmodules.txt" },
                    new DriveIndexEntry { FileId = "e", VirtualPath = @"Scenarios\Chuo\Sounds\memo.txt", Name = "memo.txt" }
                }
            };
            var filterIndex = new DriveIndex(filterData);
            AssertEqual(5, filterIndex.FindScenarioCandidates(false).Count, "Unfiltered returns all 5 .txt");
            var filtered = filterIndex.FindScenarioCandidates(true);
            AssertEqual(1, filtered.Count, "Filtered keeps only actual scenario candidate");
            AssertEqual(@"Scenarios\Chuo\Run.txt", filtered[0].VirtualPath, "Kept Run.txt");
        }

        private static void TestBveReferenceParser()
        {
            string scenarioText =
                "BveTs Scenario 2.00:utf-8\n" +
                "RouteTitle = My Route\n" +
                "Title = Rapid 1234M\n" +
                "# Route = commented.txt\n" +
                "Route = Line\\Map1.txt * 1 | Line\\Map2.txt * 2\n" +
                "Vehicle = Train\\E233.txt\n" +
                "Vehicle = Train\\383.txt ; alt\n" +
                "Image = Thumb.png\n";
            var sc = BveReferenceParser.ParseScenario(scenarioText);
            AssertEqual("Rapid 1234M", sc.Title, "Scenario title");
            AssertEqual(2, sc.Routes.Count, "RouteTitle ignored and pipe alternatives parsed");
            AssertEqual(@"Line\Map1.txt", sc.Routes[0], "Route alt 1 weight stripped");
            AssertEqual(@"Line\Map2.txt", sc.Routes[1], "Route alt 2 weight stripped");
            AssertEqual(2, sc.Vehicles.Count, "Multiple vehicles");
            AssertEqual(1, sc.Images.Count, "Scenario image");

            string mapText =
                "BveTs Map 2.02:utf-8\n" +
                "$dir = 'Sub';\n" +
                "include $dir + '\\Part.txt';\n" +
                "include $unknown + '\\Dyn.txt';\n" +
                "Structure.Load('Structures.csv'); // trailing comment\n" +
                "Sound.Load(\"Sounds.txt\");\n" +
                "Sound3D.Load('Sounds3D.txt');\n" +
                "Station.Load('Stations.txt');\n" +
                "Signal.Load('Signals.csv');\n" +
                "Beacon.Load('Beacons.csv');\n" +
                "Background.Change('BgSky');\n" +
                "Train.Add('t1', 'OtherTrain.txt', 'track1', 1);\n" +
                "Train['t2'].Load('Other2.txt', 'track2', -1);\n" +
                "BveEx.MapPlugin.Load('MapPluginUsing.xml');\n" +
                "AtsEx.MapPlugin.LoadAssembly('MapPlugins\\Legacy.dll');\n" +
                "# Structure.Load('Ignored.csv');\n";
            var mapRefs = BveReferenceParser.ParseMap(mapText);
            AssertTrue(mapRefs.Any(r => !r.IsDynamic && r.RawPath == @"Sub\Part.txt"), "Variable concat include");
            AssertTrue(mapRefs.Any(r => r.IsDynamic && r.Kind == "include"), "Unknown var flagged dynamic");
            AssertTrue(!mapRefs.Any(r => r.RawPath == "BgSky"), "Background.Change ignored");
            AssertTrue(!mapRefs.Any(r => r.RawPath == "Ignored.csv"), "Commented line ignored");
            AssertTrue(mapRefs.Any(r => r.RawPath == "OtherTrain.txt"), "Train.Add 2nd arg");
            AssertTrue(mapRefs.Any(r => r.RawPath == "Other2.txt"), "Train[].Load 1st arg");
            AssertTrue(mapRefs.Any(r => r.RawPath == "MapPluginUsing.xml"), "BveEx.MapPlugin.Load");
            AssertTrue(mapRefs.Any(r => r.RawPath == @"MapPlugins\Legacy.dll"), "Legacy AtsEx.MapPlugin.LoadAssembly");

            var list = BveReferenceParser.ParseKeyPathList("BveTs Structure List 2.00\nk1, 'Models\\A,1.x'\nk2, Models\\B.csv # cmt");
            AssertEqual(2, list.Count, "StructureList count");
            AssertEqual(@"Models\A,1.x", list[0], "Quoted comma path");

            byte[] textX = Encoding.UTF8.GetBytes("xof 0303txt 0032\nMaterial { TextureFilename { \"tex\\\\wall.png\"; } }");
            var tx = BveReferenceParser.ParseXModel(textX);
            AssertTrue(!tx.IsBinary, "Text .x detected");
            AssertContainsPath(tx.TexturePaths, @"tex\wall.png", "Text .x texture");

            byte[] binX = Encoding.ASCII.GetBytes("xof 0303bin 0032\0\0\x01\x02roof_tile.dds\0\x03");
            var bx = BveReferenceParser.ParseXModel(binX);
            AssertTrue(bx.IsBinary, "Binary .x detected");
            AssertContainsPath(bx.TexturePaths, "roof_tile.dds", "Binary .x token scan");

            var csvTex = BveReferenceParser.ParseCsvOrB3dModel("LoadTexture, face.png\nSetTexture side.bmp\n");
            AssertContainsPath(csvTex, "face.png", "CSV LoadTexture");
            AssertContainsPath(csvTex, "side.bmp", "B3D SetTexture");

            string safeXml = "<Plugins><Plugin Path=\"MapPlugins\\UpdateChecker.dll\" /></Plugins>";
            AssertContainsPath(BveReferenceParser.ParseBveExXmlPaths(safeXml, false), @"MapPlugins\UpdateChecker.dll", "BveEx XML");

            string xxeXml = "<!DOCTYPE foo [<!ENTITY xxe SYSTEM \"file:///etc/passwd\">]><Plugins><Plugin Path=\"&xxe;\" /></Plugins>";
            IList<string> xxePaths = BveReferenceParser.ParseBveExXmlPaths(xxeXml, false);
            AssertEqual(0, xxePaths.Count, "XXE DTD must be prohibited and return no paths");
        }

        private static async Task TestDependencyResolver()
        {
            Encoding sjis = Encoding.GetEncoding(932);
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var entries = new List<DriveIndexEntry>();

            Action<string, string, byte[], long> add = (id, path, bytes, sizeOverride) =>
            {
                files[id] = bytes;
                entries.Add(new DriveIndexEntry
                {
                    FileId = id,
                    Name = BvePathNormalizer.GetFileName(path),
                    VirtualPath = path,
                    Size = sizeOverride >= 0 ? sizeOverride : bytes.Length,
                    Md5Checksum = "md5_" + id,
                    ModifiedTimeUtc = "2026-12-01T00:00:00Z"
                });
            };

            add("sc", @"Scenarios\Chuo\Run.txt", sjis.GetBytes("BveTs Scenario 2.00:shift_jis\nTitle = 中央西線\nRoute = Map.txt\nVehicle = ..\\Trains\\E383\\Vehicle.txt\n"), -1);
            add("map", @"Scenarios\Chuo\Map.txt", Encoding.UTF8.GetBytes(
                "BveTs Map 2.02:utf-8\n" +
                "$sub = 'Sub';\n" +
                "include $sub + '\\Extra.txt';\n" +
                "Structure.Load('Str.csv');\n" +
                "Sound.Load('Snd.csv');\n" +
                "BveEx.MapPlugin.Load('MapPluginUsing.xml');\n"), -1);
            add("extra", @"Scenarios\Chuo\Sub\Extra.txt", Encoding.UTF8.GetBytes("BveTs Map 2.02\n# ok\n"), -1);
            add("str", @"Scenarios\Chuo\Str.csv", Encoding.UTF8.GetBytes("BveTs Structure List 2.00\np1, Models\\Post.x\n"), -1);
            add("postx", @"Scenarios\Chuo\Models\Post.x", Encoding.UTF8.GetBytes("xof 0303txt 0032\nTextureFilename { \"post.png\"; }"), -1);
            add("postpng", @"Scenarios\Chuo\Models\post.png", new byte[] { 1, 2, 3 }, -1);
            add("snd", @"Scenarios\Chuo\Snd.csv", Encoding.UTF8.GetBytes("BveTs Sound List 2.00\ns1, Audio\\Bell.wav\n"), -1);
            add("bell", @"Scenarios\Chuo\Audio\Bell.wav", new byte[] { 4, 5, 6 }, -1);
            add("mxml", @"Scenarios\Chuo\MapPluginUsing.xml", Encoding.UTF8.GetBytes("<Using><Plugin Path=\"MapPlugins\\UpdateChecker.dll\" /></Using>"), -1);
            add("ucdll", @"Scenarios\Chuo\MapPlugins\UpdateChecker.dll", new byte[] { 9, 9 }, -1);
            add("uccfg", @"Scenarios\Chuo\MapPlugins\UpdateChecker.Config.xml", Encoding.UTF8.GetBytes("<Cfg />"), -1);
            add("veh", @"Scenarios\Trains\E383\Vehicle.txt", Encoding.UTF8.GetBytes(
                "BveTs Vehicle 2.00\n" +
                "PerformanceCurve = Perf.csv\n" +
                "Panel = Panel.txt\n" +
                "Sound = Sound.txt\n" +
                "Ats32 = Ats\\Mgr32.dll\n" +
                "Ats64 = Ats\\Mgr64.dll\n"), -1);
            add("perf", @"Scenarios\Trains\E383\Perf.csv", new byte[] { 1 }, -1);
            add("panel", @"Scenarios\Trains\E383\Panel.txt", Encoding.UTF8.GetBytes("Image = Cab.png\n"), -1);
            add("cab", @"Scenarios\Trains\E383\Cab.png", new byte[] { 2 }, -1);
            add("vsnd", @"Scenarios\Trains\E383\Sound.txt", Encoding.UTF8.GetBytes("Horn = Horn.wav\n"), -1);
            add("horn", @"Scenarios\Trains\E383\Horn.wav", new byte[] { 3 }, -1);
            add("mgr32", @"Scenarios\Trains\E383\Ats\Mgr32.dll", new byte[] { 32 }, -1);
            add("mgr64", @"Scenarios\Trains\E383\Ats\Mgr64.dll", new byte[] { 64 }, -1);
            add("dm64", @"Scenarios\Trains\E383\Ats\detailmodulesx64.txt", Encoding.UTF8.GetBytes("Sub\\Child64.dll\n"), -1);
            add("ch64", @"Scenarios\Trains\E383\Ats\Sub\Child64.dll", new byte[] { 65 }, -1);
            add("notch", @"Scenarios\Trains\E383\Notch\Notch.txt", Encoding.UTF8.GetBytes("static-unreachable"), -1);
            add("richxml", @"Scenarios\BveEx.RichLoad\Run.xml", Encoding.UTF8.GetBytes("<RichLoad Image=\"../Chuo/Thumb.png\" />"), -1);
            add("thumb", @"Scenarios\Chuo\Thumb.png", new byte[] { 7 }, -1);
            // Oversized unrelated file at root and root-level plugin
            add("huge", @"Scenarios\Other99GB\Big.bin", new byte[] { 8 }, 500L * 1024 * 1024);

            // Oversized plugin folder guard test (> 5 files limit)
            add("bigsc", @"Scenarios\BigPlug\Big.txt", Encoding.UTF8.GetBytes("BveTs Scenario 2.00\nRoute = Map.txt\n"), -1);
            add("bigmap", @"Scenarios\BigPlug\Map.txt", Encoding.UTF8.GetBytes("BveTs Map 2.02\nBveEx.MapPlugin.LoadAssembly('MapPlugins\\Main.dll');\n"), -1);
            add("bigdll", @"Scenarios\BigPlug\MapPlugins\Main.dll", new byte[] { 1 }, -1);
            add("bigini", @"Scenarios\BigPlug\MapPlugins\Main.ini", new byte[] { 1 }, -1);
            for (int i = 0; i < 6; i++)
            {
                add("bigraw" + i, $@"Scenarios\BigPlug\MapPlugins\Asset{i}.bin", new byte[] { 1 }, -1);
            }

            var index = new DriveIndex(new DriveIndexData { RootFolderId = "root", Entries = entries });
            var reader = new MemoryContentReader(files);
            string tempRulePath = Path.Combine(Path.GetTempPath(), "sod_rules_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var rules = new RuleStore(tempRulePath);
                var resolver = new DependencyResolver(index, reader, rules);

                DriveIndexEntry scEntry;
                AssertTrue(index.TryGetByPath(@"Scenarios\Chuo\Run.txt", out scEntry), "Scenario exists");
                var res64 = await resolver.ResolveAsync(scEntry, new DependencyResolverOptions { Is64BitTarget = true });
                var paths = res64.PlannedFiles.Select(f => f.VirtualPath).ToList();

                AssertEqual("中央西線", res64.ScenarioTitle, "Shift-JIS scenario title");
                AssertContainsPath(paths, @"Scenarios\Chuo\Models\post.png", "Text .x texture resolved");
                AssertContainsPath(paths, @"Scenarios\Chuo\Audio\Bell.wav", "SoundList resolved");
                AssertContainsPath(paths, @"Scenarios\Chuo\MapPlugins\UpdateChecker.Config.xml", "Plugin folder sidecar auto-synced");
                AssertContainsPath(paths, @"Scenarios\Trains\E383\Ats\Sub\Child64.dll", "detailmodulesx64 chained DLL");
                AssertContainsPath(paths, @"Scenarios\BveEx.RichLoad\Run.xml", "Ancestor RichLoad XML found");
                AssertContainsPath(paths, @"Scenarios\Chuo\Thumb.png", "RichLoad thumbnail followed");
                AssertNotContainsPath(paths, @"Scenarios\Other99GB\Big.bin", "Unrelated 99GB file excluded");
                AssertNotContainsPath(paths, @"Scenarios\Trains\E383\Notch\Notch.txt", "Outside Notch not included before learning");

                // Save learned rule (survives cache deletion!)
                rules.AddExtraPath(SyncRuleScope.VehicleFolder, @"Scenarios\Trains\E383", @"Scenarios\Trains\E383\Notch", isFolder: true);
                var resLearned = await resolver.ResolveAsync(scEntry, new DependencyResolverOptions { Is64BitTarget = true });
                AssertContainsPath(resLearned.PlannedFiles.Select(f => f.VirtualPath), @"Scenarios\Trains\E383\Notch\Notch.txt", "Learned folder rule includes Notch.txt");

                // Guard test: plugin folder > MaxAutoSyncFolderFiles (5) must NOT pull .bin assets
                DriveIndexEntry bigEntry;
                AssertTrue(index.TryGetByPath(@"Scenarios\BigPlug\Big.txt", out bigEntry), "BigPlug exists");
                var resBig = await resolver.ResolveAsync(bigEntry, new DependencyResolverOptions { MaxAutoSyncFolderFiles = 5 });
                var bigPaths = resBig.PlannedFiles.Select(f => f.VirtualPath).ToList();
                AssertContainsPath(bigPaths, @"Scenarios\BigPlug\MapPlugins\Main.dll", "Guard keeps DLL");
                AssertContainsPath(bigPaths, @"Scenarios\BigPlug\MapPlugins\Main.ini", "Guard keeps sidecar .ini");
                AssertNotContainsPath(bigPaths, @"Scenarios\BigPlug\MapPlugins\Asset0.bin", "Guard blocks oversized .bin assets");
                AssertTrue(resBig.Warnings.Any(w => w.Contains("exceeded auto-sync guard")), "Guard emits warning");
            }
            finally
            {
                if (File.Exists(tempRulePath)) File.Delete(tempRulePath);
            }
        }

        private static async Task TestCircularInclude()
        {
            var files = new Dictionary<string, byte[]>
            {
                { "sc", Encoding.UTF8.GetBytes("BveTs Scenario 2.00\nRoute = A.txt\n") },
                { "a", Encoding.UTF8.GetBytes("BveTs Map 2.02\ninclude 'B.txt';\n") },
                { "b", Encoding.UTF8.GetBytes("BveTs Map 2.02\ninclude 'A.txt';\n") }
            };
            var index = new DriveIndex(new DriveIndexData
            {
                Entries = new List<DriveIndexEntry>
                {
                    new DriveIndexEntry { FileId = "sc", VirtualPath = "Run.txt", Name = "Run.txt" },
                    new DriveIndexEntry { FileId = "a", VirtualPath = "A.txt", Name = "A.txt" },
                    new DriveIndexEntry { FileId = "b", VirtualPath = "B.txt", Name = "B.txt" }
                }
            });
            var resolver = new DependencyResolver(index, new MemoryContentReader(files));
            DriveIndexEntry sc;
            index.TryGetByPath("Run.txt", out sc);
            var res = await resolver.ResolveAsync(sc, new DependencyResolverOptions());
            AssertEqual(3, res.PlannedFiles.Count, "Circular include terminates with 3 files");
        }

        private static async Task TestDependencyResolverParallelAndBudget()
        {
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var entries = new List<DriveIndexEntry>();
            Action<string, string, byte[]> add = (id, path, bytes) =>
            {
                files[id] = bytes;
                entries.Add(new DriveIndexEntry { FileId = id, Name = BvePathNormalizer.GetFileName(path), VirtualPath = path, Size = bytes.Length });
            };

            add("sc", @"Run.txt", Encoding.UTF8.GetBytes("BveTs Scenario 2.00\nRoute = Map.txt\n"));
            add("map", @"Map.txt", Encoding.UTF8.GetBytes("BveTs Map 2.02\nStructure.Load('Str.csv');\n"));
            var strSb = new StringBuilder("BveTs Structure List 2.00\n");
            for (int i = 0; i < 12; i++)
            {
                strSb.AppendLine($"k{i}, Models\\M{i}.x");
                byte[] xBytes = i == 0
                    ? Encoding.ASCII.GetBytes("xof 0303bin 0032\0\0wall.PNG\0notatex.pngx\0roof_2.dds\0")
                    : Encoding.ASCII.GetBytes($"xof 0303txt 0032\nMaterial {{ TextureFilename {{ \"tex{i}.png\"; }} }}");
                if (i != 11)
                {
                    add("m" + i, $@"Models\M{i}.x", xBytes);
                }
                else
                {
                    // Entry exists in index but reader throws -> resolver must warn & continue instead of aborting
                    entries.Add(new DriveIndexEntry { FileId = "m11", Name = "M11.x", VirtualPath = @"Models\M11.x", Size = 10 });
                }
                add("t" + i, i == 0 ? @"Models\wall.PNG" : $@"Models\tex{i}.png", new byte[] { 1 });
            }
            add("roof2", @"Models\roof_2.dds", new byte[] { 2 });
            add("str", @"Str.csv", Encoding.UTF8.GetBytes(strSb.ToString()));

            var index = new DriveIndex(new DriveIndexData { RootFolderId = "root", Entries = entries });
            var reader = new DelayedMemoryContentReader(files, delayMs: 40);
            var resolver = new DependencyResolver(index, reader);
            var progressEvents = new List<DependencyResolveProgress>();

            DriveIndexEntry scEntry;
            index.TryGetByPath("Run.txt", out scEntry);
            var res = await resolver.ResolveAsync(
                scEntry,
                new DependencyResolverOptions { MaxConcurrentReads = 8, MaxSinglePrefetchBytes = 20 },
                CancellationToken.None,
                new SyncProgress<DependencyResolveProgress>(p => progressEvents.Add(p)));

            AssertTrue(reader.MaxInFlight >= 2, $"Expected parallel model reads, got MaxInFlight={reader.MaxInFlight}");
            AssertTrue(progressEvents.Count > 0 && progressEvents.Last().CompletedReads >= 12, "Progress reported completed reads");
            var plannedPaths = res.PlannedFiles.Select(f => f.VirtualPath).ToList();
            AssertContainsPath(plannedPaths, @"Models\wall.PNG", "Binary .x uppercase ext detected");
            AssertContainsPath(plannedPaths, @"Models\roof_2.dds", "Binary .x second texture detected");
            AssertContainsPath(plannedPaths, @"Models\tex5.png", "Oversized model still parsed even when skipped from prefetch cache");
            AssertTrue(!res.PrefetchedTextBytes.ContainsKey(@"Models\M5.x"), "Model larger than MaxSinglePrefetchBytes excluded from RAM cache");
            AssertTrue(res.Warnings.Any(w => w.Contains("M11.x")), "Unreadable model emits warning without aborting route");
        }

        private static async Task TestMotorNoiseApostrophesAndSharedMapVars()
        {
            // 1. Parser-level checks for literal apostrophes and MotorNoise
            ParsedVehicleFile parsedVeh = BveReferenceParser.ParseVehicle(
                "BveTs Vehicle 2.00\n" +
                "MotorNoise = ..\\MotorNoise\\607\\MotorNoise.txt # comment\n" +
                "Sound = ..\\Sound\\M1'\\Sound.txt ; trailing note\n");
            AssertEqual(1, parsedVeh.MotorNoise.Count, "Vehicle MotorNoise extracted");
            AssertEqual(@"..\MotorNoise\607\MotorNoise.txt", parsedVeh.MotorNoise[0], "MotorNoise relative path");
            AssertEqual(1, parsedVeh.Sounds.Count, "Vehicle Sound with apostrophe parsed");
            AssertEqual(@"..\Sound\M1'\Sound.txt", parsedVeh.Sounds[0], "Vehicle Sound apostrophe path intact");

            IList<string> mnTables = BveReferenceParser.ParseMotorNoiseConfig(
                "BveTs Motor Noise\n" +
                "[Power]\n" +
                "Volume = PowerVol.csv # accel vol\n" +
                "Frequency = PowerFreq.csv\n" +
                "[Brake]\n" +
                "Volume = BrakeVol.csv ; regen vol\n" +
                "Frequency = BrakeFreq.csv\n");
            AssertEqual(4, mnTables.Count, "MotorNoise parses 4 CSV tables");
            AssertContainsPath(mnTables, "PowerVol.csv", "PowerVol.csv");
            AssertContainsPath(mnTables, "PowerFreq.csv", "PowerFreq.csv");
            AssertContainsPath(mnTables, "BrakeVol.csv", "BrakeVol.csv");
            AssertContainsPath(mnTables, "BrakeFreq.csv", "BrakeFreq.csv");

            IList<string> structPaths = BveReferenceParser.ParseKeyPathList(
                "BveTs Structure List 2.00\n" +
                "m1, structures\\KEIKYU_mike\\Train\\1000SUS\\M1'.x\n" +
                "m2, structures\\KEIKYU_mike\\Train\\hokusou7500\\M1'_3050.x # trailing comment\n" +
                "m3, structures\\KEIKYU_mike\\Train\\hokusou7500\\M1'_3050u.x;semi comment\n" +
                "m4, structures\\KEIKYU_mike\\Train\\hokusou7500\\M1'_3000.x, extraCol\n" +
                "m5, 'structures\\quoted\\a.x' # quoted with comment\n");
            AssertContainsPath(structPaths, @"structures\KEIKYU_mike\Train\1000SUS\M1'.x", "Bare apostrophe before ext");
            AssertContainsPath(structPaths, @"structures\KEIKYU_mike\Train\hokusou7500\M1'_3050.x", "Apostrophe with # comment");
            AssertContainsPath(structPaths, @"structures\KEIKYU_mike\Train\hokusou7500\M1'_3050u.x", "Apostrophe with ; comment");
            AssertContainsPath(structPaths, @"structures\KEIKYU_mike\Train\hokusou7500\M1'_3000.x", "Apostrophe with extra CSV col");
            AssertContainsPath(structPaths, @"structures\quoted\a.x", "Quoted path with comment");

            // 2. End-to-end DependencyResolver check mimicking nanakuro_KTKH + vehicle MotorNoise
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var entries = new List<DriveIndexEntry>();
            Action<string, string, string> addText = (id, path, text) =>
            {
                byte[] b = Encoding.UTF8.GetBytes(text);
                files[id] = b;
                entries.Add(new DriveIndexEntry { FileId = id, Name = BvePathNormalizer.GetFileName(path), VirtualPath = path, Size = b.Length });
            };
            Action<string, string> addBin = (id, path) =>
            {
                byte[] b = new byte[] { 1, 2, 3 };
                files[id] = b;
                entries.Add(new DriveIndexEntry { FileId = id, Name = BvePathNormalizer.GetFileName(path), VirtualPath = path, Size = b.Length });
            };

            addText("sc", @"Scenarios\914D.txt",
                "BveTs Scenario 2.00\n" +
                "Route = nanakuro\\KTKH\\Map.txt\n" +
                "Vehicle = Trains\\607\\607-1.txt\n");

            addText("veh", @"Scenarios\Trains\607\607-1.txt",
                "BveTs Vehicle 2.00\n" +
                "PerformanceCurve = ..\\Notch\\607\\Notch.txt\n" +
                "MotorNoise = ..\\MotorNoise\\607\\MotorNoise.txt\n");
            addText("notch", @"Scenarios\Trains\Notch\607\Notch.txt",
                "[Power]\n" +
                "Params = Power\\Params.csv\n" +
                "Force = Power\\Force.csv\n" +
                "MaxForce = Power\\ForceMax.csv\n" +
                "Current = Power\\Current.csv\n" +
                "MaxCurrent = Power\\CurrentMax.csv\n" +
                "NoLoadCurrent = Power\\Current0.csv\n" +
                "[Brake]\n" +
                "Params = Brake\\Params.csv\n" +
                "Force = Brake\\Force.csv\n" +
                "MaxForce = Brake\\ForceMax.csv\n" +
                "Current = Brake\\Current.csv\n" +
                "MaxCurrent = Brake\\CurrentMax.csv\n" +
                "NoLoadCurrent = Brake\\Current0.csv\n");
            foreach (string side in new[] { "Power", "Brake" })
            {
                foreach (string fn in new[] { "Params.csv", "Force.csv", "ForceMax.csv", "Current.csv", "CurrentMax.csv", "Current0.csv" })
                {
                    addText($"n_{side}_{fn}", $@"Scenarios\Trains\Notch\607\{side}\{fn}", "BveTs Vehicle Performance Table 2.01\n");
                }
            }
            addText("mn", @"Scenarios\Trains\MotorNoise\607\MotorNoise.txt",
                "[Power]\nVolume = PowerVol.csv\nFrequency = PowerFreq.csv\n[Brake]\nVolume = BrakeVol.csv\nFrequency = BrakeFreq.csv\n");
            addText("pv", @"Scenarios\Trains\MotorNoise\607\PowerVol.csv", "Bvets Motor Noise Table 1.00\n");
            addText("pf", @"Scenarios\Trains\MotorNoise\607\PowerFreq.csv", "Bvets Motor Noise Table 1.00\n");
            addText("bv", @"Scenarios\Trains\MotorNoise\607\BrakeVol.csv", "Bvets Motor Noise Table 1.00\n");
            addText("bf", @"Scenarios\Trains\MotorNoise\607\BrakeFreq.csv", "Bvets Motor Noise Table 1.00\n");

            addText("map", @"Scenarios\nanakuro\KTKH\Map.txt",
                "BveTs Map 2.02\n" +
                "include 'vars.txt';\n" +
                "Structure.Load($strList);\n" +
                "$trainDir = '.';\n" +
                "Include 'tsutei_senbetsu\\tsutei_kido2.txt';\n" +
                "include'tsutei_kawasaki.txt';\n" +
                "$partFile = 'after_rebind_A.csv';\n" +
                "include 'rebind_holder.txt';\n" +
                "$partFile = 'after_rebind_B.csv';\n" +
                "include 'rebind_holder2.txt';\n" +
                "0; $ml = 'T-multi.txt'; Train.Add(\n" +
                "  '914D(1)',\n" +
                "  $ml,\n" +
                "  'track1',\n" +
                "  1\n" +
                ");\n" +
                "Train [ 'k]1' ] . Load ( 'T-spaced.txt' , 'track1' , -1 ) ;\n" +
                "include 'sub\\' + 'concat_map.txt';\n");

            addText("vars", @"Scenarios\nanakuro\KTKH\vars.txt",
                "BveTs Map 2.02\n" +
                "$strList = '914D_Structures.csv';\n");
            addText("str", @"Scenarios\nanakuro\KTKH\914D_Structures.csv",
                "BveTs Structure List 2.00\n" +
                "a, structures\\KEIKYU_mike\\Train\\1000SUS\\M1'.x,,,\n" +
                "b, structures\\KEIKYU_mike\\Train\\hokusou7500\\M1'_3050.x # trailing comment\n" +
                "c, structures\\KEIKYU_mike\\Train\\hokusou7500\\M1'_3050u.x;semi\n" +
                "d, structures\\KEIKYU_mike\\Train\\hokusou7500\\M1'_3000.x,,,\n");
            addBin("x1", @"Scenarios\nanakuro\KTKH\structures\KEIKYU_mike\Train\1000SUS\M1'.x");
            addBin("x2", @"Scenarios\nanakuro\KTKH\structures\KEIKYU_mike\Train\hokusou7500\M1'_3050.x");
            addBin("x3", @"Scenarios\nanakuro\KTKH\structures\KEIKYU_mike\Train\hokusou7500\M1'_3050u.x");
            addBin("x4", @"Scenarios\nanakuro\KTKH\structures\KEIKYU_mike\Train\hokusou7500\M1'_3000.x");

            // Exact real-world layout from nanakuro_KTKH:
            // tsutei_senbetsu\tsutei_kido2.txt references 'T-tsutei.txt' (and BOTH KTKH\ and tsutei_senbetsu\ have a copy).
            // BVE5/6 expands `include` into Map.txt, so KTKH\T-tsutei.txt MUST win.
            addText("tsutei", @"Scenarios\nanakuro\KTKH\tsutei_senbetsu\tsutei_kido2.txt",
                "BveTs Map 2.00:shift_jis\n" +
                "Train.Add('kd101', $trainDir + '\\T-tsutei.txt', 'KK35_2', -1);\n" +
                "Train.Add('fb1', 'T-only-sub.txt', 'KK35_2', -1);\n");
            addText("ttsutei_root", @"Scenarios\nanakuro\KTKH\T-tsutei.txt", "BveTs Train 1.00\n");
            addText("ttsutei_sub", @"Scenarios\nanakuro\KTKH\tsutei_senbetsu\T-tsutei.txt", "BveTs Train 1.00\n");
            addText("tonlysub", @"Scenarios\nanakuro\KTKH\tsutei_senbetsu\T-only-sub.txt", "BveTs Train 1.00\n");
            addText("tkawasaki", @"Scenarios\nanakuro\KTKH\tsutei_kawasaki.txt", "BveTs Map 2.00\n");

            addText("rh1", @"Scenarios\nanakuro\KTKH\rebind_holder.txt", "BveTs Map 2.02\nStructure.Load($partFile);\n");
            addText("rh2", @"Scenarios\nanakuro\KTKH\rebind_holder2.txt", "BveTs Map 2.02\nStructure.Load($partFile);\n");
            addText("ra", @"Scenarios\nanakuro\KTKH\after_rebind_A.csv", "BveTs Structure List 2.00\n");
            addText("rb", @"Scenarios\nanakuro\KTKH\after_rebind_B.csv", "BveTs Structure List 2.00\n");

            addText("tmulti", @"Scenarios\nanakuro\KTKH\T-multi.txt", "BveTs Train 1.00\n");
            addText("tspaced", @"Scenarios\nanakuro\KTKH\T-spaced.txt", "BveTs Train 1.00\n");
            addText("concat", @"Scenarios\nanakuro\KTKH\sub\concat_map.txt", "BveTs Map 2.02\n");

            var index = new DriveIndex(new DriveIndexData { RootFolderId = "root", Entries = entries });
            var resolver = new DependencyResolver(index, new MemoryContentReader(files));
            DriveIndexEntry scEntry;
            index.TryGetByPath(@"Scenarios\914D.txt", out scEntry);
            var res = await resolver.ResolveAsync(scEntry, new DependencyResolverOptions());
            var paths = res.PlannedFiles.Select(f => f.VirtualPath).ToList();

            AssertContainsPath(paths, @"Scenarios\Trains\Notch\607\Notch.txt", "Notch.txt resolved");
            foreach (string side in new[] { "Power", "Brake" })
            {
                foreach (string fn in new[] { "Params.csv", "Force.csv", "ForceMax.csv", "Current.csv", "CurrentMax.csv", "Current0.csv" })
                {
                    AssertContainsPath(paths, $@"Scenarios\Trains\Notch\607\{side}\{fn}", $"{side}\\{fn} resolved");
                }
            }
            AssertContainsPath(paths, @"Scenarios\Trains\MotorNoise\607\MotorNoise.txt", "MotorNoise.txt resolved");
            AssertContainsPath(paths, @"Scenarios\Trains\MotorNoise\607\PowerVol.csv", "PowerVol.csv resolved");
            AssertContainsPath(paths, @"Scenarios\Trains\MotorNoise\607\PowerFreq.csv", "PowerFreq.csv resolved");
            AssertContainsPath(paths, @"Scenarios\Trains\MotorNoise\607\BrakeVol.csv", "BrakeVol.csv resolved");
            AssertContainsPath(paths, @"Scenarios\Trains\MotorNoise\607\BrakeFreq.csv", "BrakeFreq.csv resolved");
            AssertContainsPath(paths, @"Scenarios\nanakuro\KTKH\structures\KEIKYU_mike\Train\1000SUS\M1'.x", "M1'.x resolved");
            AssertContainsPath(paths, @"Scenarios\nanakuro\KTKH\structures\KEIKYU_mike\Train\hokusou7500\M1'_3050.x", "M1'_3050.x resolved");
            AssertContainsPath(paths, @"Scenarios\nanakuro\KTKH\structures\KEIKYU_mike\Train\hokusou7500\M1'_3050u.x", "M1'_3050u.x resolved");
            AssertContainsPath(paths, @"Scenarios\nanakuro\KTKH\structures\KEIKYU_mike\Train\hokusou7500\M1'_3000.x", "M1'_3000.x resolved");
            AssertContainsPath(paths, @"Scenarios\nanakuro\KTKH\T-tsutei.txt", "T-tsutei.txt resolved relative to root Map.txt");
            AssertNotContainsPath(paths, @"Scenarios\nanakuro\KTKH\tsutei_senbetsu\T-tsutei.txt", "Subfolder duplicate not picked over root Map.txt target");
            AssertContainsPath(paths, @"Scenarios\nanakuro\KTKH\tsutei_senbetsu\T-only-sub.txt", "Fallback resolves file only under included map folder");
            AssertTrue(res.Warnings.Any(w => w.Contains("T-only-sub.txt")), "Fallback emits diagnostic warning");
            AssertContainsPath(paths, @"Scenarios\nanakuro\KTKH\tsutei_kawasaki.txt", "include without space resolved");
            AssertContainsPath(paths, @"Scenarios\nanakuro\KTKH\after_rebind_A.csv", "Ordered rebind A resolved");
            AssertContainsPath(paths, @"Scenarios\nanakuro\KTKH\after_rebind_B.csv", "Ordered rebind B resolved");
            AssertContainsPath(paths, @"Scenarios\nanakuro\KTKH\T-multi.txt", "Multi-line Train.Add with ) in key and inline $ml resolved");
            AssertContainsPath(paths, @"Scenarios\nanakuro\KTKH\T-spaced.txt", "Spaced Train['k]1'].Load resolved");
            AssertContainsPath(paths, @"Scenarios\nanakuro\KTKH\sub\concat_map.txt", "include string concat with trailing backslash resolved");
            AssertEqual(0, res.UnresolvedReferences.Count, "No unresolved references: " + string.Join("; ", res.UnresolvedReferences.Select(u => u.RawReference + ":" + u.Reason)));
        }

        private static async Task TestModelEncodingNfcAndPluginSubfolder()
        {
            Encoding sjis = Encoding.GetEncoding(932);

            // 1. Shift-JIS text .x
            byte[] sjisTextX = sjis.GetBytes("xof 0303txt 0032\nMaterial { TextureFilename { \"外観.png\"; } }");
            ParsedXModelResult textXRes = BveReferenceParser.ParseXModel(sjisTextX);
            AssertTrue(!textXRes.IsBinary && !textXRes.IsCompressed, "Shift-JIS text .x detected as text");
            AssertContainsPath(textXRes.TexturePaths, "外観.png", "Shift-JIS text .x Japanese texture extracted");

            // 2. Binary .x with DirectX TOKEN_STRING (Shift-JIS + space + apostrophe + parens) + raw fallback
            byte[] jpTexBytes = sjis.GetBytes("京急 ビルM1'(1).png");
            var binStream = new MemoryStream();
            byte[] binHdr = Encoding.ASCII.GetBytes("xof 0303bin 0032");
            binStream.Write(binHdr, 0, binHdr.Length);
            binStream.Write(new byte[] { 0x02, 0x00 }, 0, 2);
            binStream.Write(BitConverter.GetBytes((uint)jpTexBytes.Length), 0, 4);
            binStream.Write(jpTexBytes, 0, jpTexBytes.Length);
            byte[] rawFallback = Encoding.ASCII.GetBytes("\0M1'.png\0bill(2).dds\0");
            binStream.Write(rawFallback, 0, rawFallback.Length);

            ParsedXModelResult binXRes = BveReferenceParser.ParseXModel(binStream.ToArray());
            AssertTrue(binXRes.IsBinary && !binXRes.IsCompressed, "Binary .x detected cleanly");
            AssertContainsPath(binXRes.TexturePaths, "京急 ビルM1'(1).png", "TOKEN_STRING Shift-JIS + space + parens + apostrophe extracted");
            AssertNotContainsPath(binXRes.TexturePaths, "M1'(1).png", "TOKEN_STRING range suppresses partial suffix duplicate");
            AssertContainsPath(binXRes.TexturePaths, "M1'.png", "Fallback scan keeps apostrophe");
            AssertContainsPath(binXRes.TexturePaths, "bill(2).dds", "Fallback scan keeps parens");

            // 3. Compressed .x (bzip)
            byte[] bzipX = Encoding.ASCII.GetBytes("xof 0303bzip0032\x01\x02\x03\x04compressed");
            ParsedXModelResult bzipRes = BveReferenceParser.ParseXModel(bzipX);
            AssertTrue(bzipRes.IsBinary && bzipRes.IsCompressed, "bzip .x flagged IsCompressed");
            AssertEqual(0, bzipRes.TexturePaths.Count, "bzip .x skips garbage binary scan");

            // 4. CSV/B3D LoadTexture / SetTexture / [Texture] Load (daytime + nighttime)
            IList<string> csvTex = BveReferenceParser.ParseCsvOrB3dModel(
                "CreateMeshBuilder\n" +
                "LoadTexture, day.png, night.png ; comment\n" +
                "SetTexture, day2.bmp, night2.bmp # comment\n" +
                "Load, not_a_texture.csv\n");
            AssertContainsPath(csvTex, "day.png", "CSV daytime texture");
            AssertContainsPath(csvTex, "night.png", "CSV nighttime texture");
            AssertContainsPath(csvTex, "day2.bmp", "CSV SetTexture daytime");
            AssertContainsPath(csvTex, "night2.bmp", "CSV SetTexture nighttime");
            AssertNotContainsPath(csvTex, "not_a_texture.csv", "Load outside [Texture] ignored");

            IList<string> b3dTex = BveReferenceParser.ParseCsvOrB3dModel(
                "[MeshBuilder]\n" +
                "Load ignored.png\n" +
                "[Texture]\n" +
                "Load day3.png, night3.png\n" +
                "Load non_image_value\n");
            AssertContainsPath(b3dTex, "day3.png", "B3D [Texture] Load daytime");
            AssertContainsPath(b3dTex, "night3.png", "B3D [Texture] Load nighttime");
            AssertNotContainsPath(b3dTex, "ignored.png", "B3D Load outside [Texture] ignored");
            AssertNotContainsPath(b3dTex, "non_image_value", "B3D Load non-image skipped");

            // 5. DriveIndex NFC / NFD normalization fallback
            string nfdBus = "ハ\u3099ス.png";
            string nfcBus = "バス.png";
            string nfcPan = "パン.png";
            string nfdPan = "ハ\u309aン.png";
            var nfcIdx = new DriveIndex(new DriveIndexData
            {
                RootFolderId = "root",
                Entries = new List<DriveIndexEntry>
                {
                    new DriveIndexEntry { FileId = "b1", Name = nfdBus, VirtualPath = @"Tex\" + nfdBus },
                    new DriveIndexEntry { FileId = "p1", Name = nfcPan, VirtualPath = @"Tex\" + nfcPan }
                }
            });
            DriveIndexEntry found;
            AssertTrue(nfcIdx.TryGetByPath(@"Tex\" + nfcBus, out found) && found.FileId == "b1", "NFC query resolves NFD Drive entry");
            AssertTrue(nfcIdx.TryGetByPath(@"Tex\" + nfdPan, out found) && found.FileId == "p1", "NFD query resolves NFC Drive entry");

            // 6. DependencyResolver: C-ATS\20\DetailManager.dll recursive sync + vehicle-root protection + bzip warning
            var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var entries = new List<DriveIndexEntry>();
            Action<string, string, byte[]> addBytes = (id, path, bytes) =>
            {
                files[id] = bytes;
                entries.Add(new DriveIndexEntry { FileId = id, Name = BvePathNormalizer.GetFileName(path), VirtualPath = path, Size = bytes.Length });
            };

            addBytes("sc", @"Scenarios\Run.txt", Encoding.UTF8.GetBytes(
                "BveTs Scenario 2.00\n" +
                "Route = Route\\Map.txt\n" +
                "Vehicle = Trains\\607\\607.txt\n"));
            addBytes("map", @"Scenarios\Route\Map.txt", Encoding.UTF8.GetBytes(
                "BveTs Map 2.02\nStructure.Load('Str.csv');\n"));
            addBytes("str", @"Scenarios\Route\Str.csv", Encoding.UTF8.GetBytes(
                "BveTs Structure List 2.00\nc1, comp.x\n"));
            addBytes("cx", @"Scenarios\Route\comp.x", bzipX);

            addBytes("veh", @"Scenarios\Trains\607\607.txt", Encoding.UTF8.GetBytes(
                "BveTs Vehicle 2.00\n" +
                "Ats = ..\\C-ATS\\20\\DetailManager.dll\n" +
                "Ats64 = RootHelper.dll\n"));
            addBytes("dm", @"Scenarios\Trains\C-ATS\20\DetailManager.dll", new byte[] { 1 });
            addBytes("cfg", @"Scenarios\Trains\C-ATS\20\config.ini", new byte[] { 2 });
            addBytes("voice", @"Scenarios\Trains\C-ATS\20\Sub\Voice.wav", new byte[] { 3 });
            addBytes("old", @"Scenarios\Trains\C-ATS\19\old.wav", new byte[] { 4 });
            addBytes("rh", @"Scenarios\Trains\607\RootHelper.dll", new byte[] { 5 });
            addBytes("unrelated", @"Scenarios\Trains\607\Sub\Unrelated.bin", new byte[] { 6 });

            var index = new DriveIndex(new DriveIndexData { RootFolderId = "root", Entries = entries });
            var resolver = new DependencyResolver(index, new MemoryContentReader(files));
            DriveIndexEntry scEntry;
            index.TryGetByPath(@"Scenarios\Run.txt", out scEntry);
            var res = await resolver.ResolveAsync(scEntry, new DependencyResolverOptions { Is64BitTarget = true });
            var paths = res.PlannedFiles.Select(f => f.VirtualPath).ToList();

            AssertContainsPath(paths, @"Scenarios\Trains\C-ATS\20\config.ini", "C-ATS/20 config synced");
            AssertContainsPath(paths, @"Scenarios\Trains\C-ATS\20\Sub\Voice.wav", "C-ATS/20 nested Voice.wav synced");
            AssertNotContainsPath(paths, @"Scenarios\Trains\C-ATS\19\old.wav", "Sibling C-ATS/19 NOT synced");
            AssertContainsPath(paths, @"Scenarios\Trains\607\RootHelper.dll", "Vehicle-root DLL synced");
            AssertNotContainsPath(paths, @"Scenarios\Trains\607\Sub\Unrelated.bin", "Vehicle-root subfolder NOT auto-synced by DLL");
            AssertTrue(res.Warnings.Any(w => w.Contains("Compressed .x model")), "Compressed .x emits specific warning");

            // 7. Trailing-dot panel images (Win32 strips trailing dots) + spaced Vehicle Sound keys
            string normDot;
            AssertTrue(BvePathNormalizer.TryResolveRelative(@"Panel\607.txt", "prs_low.png.", out normDot), "Trailing dot path resolves");
            AssertEqual(@"Panel\prs_low.png", normDot, "Trailing dot stripped matching Win32");

            IList<string> panelPaths = BveReferenceParser.ParsePanelConfig(
                "[Needle]\n" +
                "DaytimeImage = prs_low.png.\n" +
                "NighttimeImage = prs_low_n.png.\n" +
                "CustomKey = gauge.png.\n");
            AssertContainsPath(panelPaths, "prs_low.png.", "Panel DaytimeImage extracted");
            AssertContainsPath(panelPaths, "prs_low_n.png.", "Panel NighttimeImage extracted");
            AssertContainsPath(panelPaths, "gauge.png.", "Panel extension check ignores trailing dot");

            IList<string> soundPaths = BveReferenceParser.ParseVehicleSoundConfig(
                "BveTs Vehicle Sound 3.01\n" +
                "[Brake]\n" +
                "BC Release High = AirHigh.wav\n" +
                "BC Release = Air.wav\n" +
                "BC Release Full = AirZero.wav\n" +
                "[Door]\n" +
                "Open Left = DoorOpn_u.wav\n" +
                "Open Right = DoorOpn_y.wav\n" +
                "Close Left = DoorCls_u1.wav\n" +
                "Close Right = DoorCls_y.wav\n");
            AssertContainsPath(soundPaths, "AirHigh.wav", "Spaced key BC Release High");
            AssertContainsPath(soundPaths, "Air.wav", "Spaced key BC Release");
            AssertContainsPath(soundPaths, "AirZero.wav", "Spaced key BC Release Full");
            AssertContainsPath(soundPaths, "DoorOpn_u.wav", "Spaced key Open Left");
            AssertContainsPath(soundPaths, "DoorOpn_y.wav", "Spaced key Open Right");
            AssertContainsPath(soundPaths, "DoorCls_u1.wav", "Spaced key Close Left");
            AssertContainsPath(soundPaths, "DoorCls_y.wav", "Spaced key Close Right");

            // 8. Excel-saved CSV header with trailing commas (:shift_jis,,,,,,), GetExtension trailing dots, per-vehicle BveEX XML
            byte[] csvHeaderBytes = Encoding.ASCII.GetBytes("BveTs Station List 2.00:shift_jis,,,,,,,,,,,,\r\nKK34,Station");
            DecodedText csvDecoded = BveEncodingDetector.Decode(csvHeaderBytes);
            AssertEqual("shift_jis", csvDecoded.EncodingName, "Header encoding with trailing commas matched Stage 2");

            AssertEqual(".png", BvePathNormalizer.GetExtension("prs_low.png."), "GetExtension strips trailing dot");
            AssertEqual(".x", BvePathNormalizer.GetExtension(@"Models\m.x. "), "GetExtension strips trailing dot and space");

            addBytes("perveh_xml", @"Scenarios\Trains\607\607.VehiclePluginUsing.xml", Encoding.UTF8.GetBytes(
                "<?xml version=\"1.0\" encoding=\"utf-8\"?><BveExPluginUsing><Assembly Path=\"BveExPlugins\\PerVehicle.dll\" /></BveExPluginUsing>"));
            addBytes("perveh_dll", @"Scenarios\Trains\607\BveExPlugins\PerVehicle.dll", new byte[] { 7 });
            var perVehIdx = new DriveIndex(new DriveIndexData { RootFolderId = "root", Entries = entries });
            var perVehResolver = new DependencyResolver(perVehIdx, new MemoryContentReader(files));
            DriveIndexEntry scEntry2;
            perVehIdx.TryGetByPath(@"Scenarios\Run.txt", out scEntry2);
            var perVehRes = await perVehResolver.ResolveAsync(scEntry2, new DependencyResolverOptions { Is64BitTarget = true });
            var perVehPaths = perVehRes.PlannedFiles.Select(f => f.VirtualPath).ToList();
            AssertContainsPath(perVehPaths, @"Scenarios\Trains\607\607.VehiclePluginUsing.xml", "Per-vehicle VehiclePluginUsing.xml discovered");
            AssertContainsPath(perVehPaths, @"Scenarios\Trains\607\BveExPlugins\PerVehicle.dll", "Per-vehicle BveEX DLL resolved");
        }

        private sealed class DelayedMemoryContentReader : IDriveContentReader
        {
            private readonly Dictionary<string, byte[]> _files;
            private readonly int _delayMs;
            private int _inFlight;
            public int MaxInFlight;

            public DelayedMemoryContentReader(Dictionary<string, byte[]> files, int delayMs)
            {
                _files = files;
                _delayMs = delayMs;
            }

            public async Task<byte[]> ReadBytesAsync(DriveIndexEntry entry, CancellationToken cancellationToken)
            {
                int cur = Interlocked.Increment(ref _inFlight);
                int prev;
                do
                {
                    prev = Volatile.Read(ref MaxInFlight);
                    if (cur <= prev) break;
                }
                while (Interlocked.CompareExchange(ref MaxInFlight, cur, prev) != prev);

                try
                {
                    await Task.Delay(_delayMs, cancellationToken).ConfigureAwait(false);
                    byte[] bytes;
                    if (!_files.TryGetValue(entry.EffectiveFileId, out bytes))
                    {
                        throw new FileNotFoundException("Mock missing: " + entry.EffectiveFileId);
                    }
                    return bytes;
                }
                finally
                {
                    Interlocked.Decrement(ref _inFlight);
                }
            }
        }

        private static void TestDllInspector()
        {
            string trustPath = Path.Combine(Path.GetTempPath(), "sod_trust_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var trust = new TrustStore(trustPath);
                var planned = new List<DriveIndexEntry>
                {
                    new DriveIndexEntry { FileId = "1", VirtualPath = @"A\Test.dll", Size = 100, Md5Checksum = "aaa" },
                    new DriveIndexEntry { FileId = "2", VirtualPath = @"A\Safe.png", Size = 50, Md5Checksum = "bbb" }
                };

                var f1 = DllInspector.InspectEntries(planned, trust);
                AssertEqual(1, f1.Count, "Only executable flagged");
                AssertEqual(BinaryTrustStatus.New, f1[0].Status, "New DLL flagged");

                trust.Trust(@"A\Test.dll", "MD5", "aaa", 100);
                AssertEqual(BinaryTrustStatus.Trusted, DllInspector.InspectEntries(planned, trust)[0].Status, "Trusted when hash matches");

                planned[0].Md5Checksum = "ccc";
                AssertEqual(BinaryTrustStatus.Modified, DllInspector.InspectEntries(planned, trust)[0].Status, "Modified when hash changes");

                planned[0].Md5Checksum = "";
                AssertEqual(BinaryTrustStatus.Modified, DllInspector.InspectEntries(planned, trust)[0].Status, "Modified when hash unknown");
            }
            finally
            {
                if (File.Exists(trustPath)) File.Delete(trustPath);
            }
        }

        private static void TestSessionCacheManager()
        {
            string root = Path.Combine(Path.GetTempPath(), "sod_cache_" + Guid.NewGuid().ToString("N"));
            string pendingFile = Path.Combine(root + "_meta", "pending-delete.json");
            try
            {
                var mgr = new SessionCacheManager(root, pendingFile);
                string liveDir = mgr.CreateSessionDirectory(1001, "1001_live");
                string deadDir = mgr.CreateSessionDirectory(2002, "2002_dead");
                File.WriteAllBytes(Path.Combine(liveDir, "a.bin"), new byte[1024]);
                File.WriteAllBytes(Path.Combine(deadDir, "b.bin"), new byte[1024]);

                CleanupReport rep = mgr.CleanupStaleSessions(pid => pid == 1001);
                AssertEqual(1, rep.DeletedSessions, "Dead PID session removed");
                AssertEqual(1, rep.SkippedActiveSessions, "Live PID session protected");
                AssertTrue(Directory.Exists(liveDir), "Live session preserved");
                AssertTrue(!Directory.Exists(deadDir), "Dead session deleted");

                // Pending delete retry
                string staleFile = Path.Combine(root, "locked.dll");
                File.WriteAllText(staleFile, "locked");
                JsonFileStore.SaveAtomic(pendingFile, new PendingDeleteList { Paths = new List<string> { staleFile } });
                CleanupReport rep2 = mgr.CleanupStaleSessions(pid => pid == 1001);
                AssertEqual(1, rep2.DeletedPendingPaths, "Pending file cleaned up");
                AssertTrue(!File.Exists(staleFile), "Locked file removed");

                // LRU eviction
                string oldDir = mgr.CreateSessionDirectory(3003, "3003_old");
                string midDir = mgr.CreateSessionDirectory(4004, "4004_mid");
                File.WriteAllBytes(Path.Combine(oldDir, "o.bin"), new byte[2048]);
                File.WriteAllBytes(Path.Combine(midDir, "m.bin"), new byte[2048]);
                // Give oldDir an older LastAccessedUtc
                var oldLockPath = Path.Combine(oldDir, SessionCacheManager.LockFileName);
                var oldLock = JsonFileStore.LoadOrDefault(oldLockPath, () => new SessionLockInfo());
                oldLock.LastAccessedUtc = "2020-01-01T00:00:00Z";
                JsonFileStore.SaveAtomic(oldLockPath, oldLock);

                int evicted = mgr.EnforceLruLimit(3500, activeSessionDir: liveDir, isPidAlive: pid => pid == 1001);
                AssertEqual(1, evicted, "Oldest non-active session evicted");
                AssertTrue(!Directory.Exists(oldDir), "Oldest evicted");
                AssertTrue(Directory.Exists(midDir), "Newer kept");
                AssertTrue(Directory.Exists(liveDir), "Active protected");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, true);
                if (Directory.Exists(root + "_meta")) Directory.Delete(root + "_meta", true);
            }
        }

        private static void TestDriveUrlParser()
        {
            string id;
            AssertTrue(DriveUrlParser.TryExtractId("https://drive.google.com/drive/folders/1AbCdEfGhIjKlMnOpQrStUvWx?usp=sharing", out id), "Folder URL");
            AssertEqual("1AbCdEfGhIjKlMnOpQrStUvWx", id, "Folder ID");

            AssertTrue(DriveUrlParser.TryExtractId("https://drive.google.com/file/d/1XyZ_1234567890-abc/view", out id), "File URL");
            AssertEqual("1XyZ_1234567890-abc", id, "File ID");

            AssertTrue(DriveUrlParser.TryExtractId("https://drive.google.com/open?id=1OpenIdValue123456", out id), "Open query URL");
            AssertEqual("1OpenIdValue123456", id, "Open ID");

            AssertTrue(DriveUrlParser.TryExtractId("1RawFileId_0987654321", out id), "Raw ID");
            AssertEqual("1RawFileId_0987654321", id, "Raw ID value");

            AssertTrue(!DriveUrlParser.TryExtractId("not a valid url!", out id), "Invalid input rejected");
        }

        private static async Task TestOAuthClient()
        {
            string tokenPath = Path.Combine(Path.GetTempPath(), "sod_tok_" + Guid.NewGuid().ToString("N") + ".dat");
            try
            {
                var creds = new OAuthClientCredentials { ClientId = "cid", ClientSecret = "sec", TokenUri = "https://mock.oauth/token" };
                var handler = new MockHttpHandler(req =>
                {
                    string form = req.Content.ReadAsStringAsync().Result;
                    if (form.Contains("refresh_token=expired_rt"))
                    {
                        return JsonResp(HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\",\"error_description\":\"Token expired\"}");
                    }
                    return JsonResp(HttpStatusCode.OK, "{\"access_token\":\"new_at\",\"expires_in\":3600,\"token_type\":\"Bearer\"}");
                });

                var oauth = new GoogleOAuthClient(creds, tokenPath, new TestXorProtector(), new HttpClient(handler));
                string verifier = GoogleOAuthClient.CreateCodeVerifier();
                string challenge = GoogleOAuthClient.CreateCodeChallengeS256(verifier);
                AssertTrue(verifier.Length >= 40 && !verifier.Contains("="), "PKCE verifier base64url");
                AssertTrue(challenge.Length >= 40 && !challenge.Contains("+") && !challenge.Contains("/"), "PKCE challenge base64url");

                string urlNoConsent = oauth.BuildAuthorizationUrl("http://127.0.0.1:9999/", "st1", challenge, forceConsent: false);
                AssertTrue(!urlNoConsent.Contains("prompt=consent"), "No prompt=consent when reusing");
                AssertTrue(urlNoConsent.Contains("drive.readonly"), "drive.readonly scope");

                oauth.SaveToken(new StoredOAuthToken
                {
                    AccessToken = "old_at",
                    RefreshToken = "valid_rt",
                    ExpiresAtUtc = "2020-01-01T00:00:00Z"
                });
                AssertTrue(!Encoding.UTF8.GetString(File.ReadAllBytes(tokenPath)).Contains("valid_rt"), "Token stored encrypted");
                AssertEqual("new_at", await oauth.GetValidAccessTokenAsync(), "Refreshed token returned");

                oauth.SaveToken(new StoredOAuthToken
                {
                    AccessToken = "old_at",
                    RefreshToken = "expired_rt",
                    ExpiresAtUtc = "2020-01-01T00:00:00Z"
                });
                bool threwReauth = false;
                try { await oauth.GetValidAccessTokenAsync(); }
                catch (OAuthReauthRequiredException) { threwReauth = true; }
                AssertTrue(threwReauth, "invalid_grant maps to OAuthReauthRequiredException");
            }
            finally
            {
                if (File.Exists(tokenPath)) File.Delete(tokenPath);
            }
        }

        private static async Task TestDriveApiClient()
        {
            var tokenProvider = new StaticTokenProvider("tok123");
            int retryAttempts = 0;
            byte[] goodBytes = Encoding.UTF8.GetBytes("hello-bve-drive");
            string goodMd5 = ComputeMd5Hex(goodBytes);

            var handler = new MockHttpHandler(req =>
            {
                string url = req.RequestUri.ToString();
                if (url.Contains("/changes/startPageToken"))
                {
                    AssertTrue(url.Contains("supportsAllDrives=true"), "startPageToken supportsAllDrives");
                    return JsonResp(HttpStatusCode.OK, "{\"startPageToken\":\"100\"}");
                }
                if (url.Contains("/files?q="))
                {
                    AssertTrue(url.Contains("supportsAllDrives=true") && url.Contains("includeItemsFromAllDrives=true"), "List uses shared drives");
                    AssertTrue(Uri.UnescapeDataString(url).Contains("trashed = false"), "List filters trashed");
                    if (!url.Contains("pageToken=p2"))
                    {
                        return JsonResp(HttpStatusCode.OK, "{\"nextPageToken\":\"p2\",\"files\":[{\"id\":\"f1\",\"name\":\"Run.txt\",\"mimeType\":\"text/plain\",\"parents\":[\"root\"],\"size\":\"15\",\"modifiedTime\":\"2026-01-01T00:00:00Z\",\"md5Checksum\":\"" + goodMd5 + "\"}]}");
                    }
                    return JsonResp(HttpStatusCode.OK, "{\"files\":[{\"id\":\"f2\",\"name\":\"Trashed.txt\",\"mimeType\":\"text/plain\",\"parents\":[\"root\"],\"trashed\":true}]}");
                }
                if (url.Contains("/changes?pageToken=100"))
                {
                    return JsonResp(HttpStatusCode.OK, "{\"newStartPageToken\":\"105\",\"changes\":[{\"fileId\":\"f1\",\"removed\":true},{\"fileId\":\"f3\",\"file\":{\"id\":\"f3\",\"name\":\"New.txt\",\"mimeType\":\"text/plain\",\"parents\":[\"root\"],\"size\":\"5\",\"modifiedTime\":\"2026-02-01T00:00:00Z\"}}]}");
                }
                if (url.Contains("/files/f_retry?alt=media"))
                {
                    retryAttempts++;
                    if (retryAttempts == 1)
                    {
                        return JsonResp((HttpStatusCode)429, "{\"error\":{\"code\":429,\"message\":\"Rate limit\",\"errors\":[{\"reason\":\"rateLimitExceeded\"}]}}");
                    }
                    AssertTrue(req.Headers.Contains("X-Goog-Drive-Resource-Keys"), "ResourceKey header forwarded");
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(goodBytes) };
                }
                if (url.Contains("/files/f_abuse?alt=media"))
                {
                    if (!url.Contains("acknowledgeAbuse=true"))
                    {
                        return JsonResp(HttpStatusCode.Forbidden, "{\"error\":{\"code\":403,\"message\":\"Abuse\",\"errors\":[{\"reason\":\"cannotDownloadAbusiveFile\"}]}}");
                    }
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(goodBytes) };
                }
                if (url.Contains("/files/f_quota?alt=media"))
                {
                    return JsonResp(HttpStatusCode.Forbidden, "{\"error\":{\"code\":403,\"message\":\"Quota\",\"errors\":[{\"reason\":\"downloadQuotaExceeded\"}]}}");
                }
                return JsonResp(HttpStatusCode.NotFound, "{\"error\":{\"code\":404,\"message\":\"Not found\"}}");
            });

            var client = new GoogleDriveApiClient(tokenProvider, new HttpClient(handler), maxRetries: 3, baseRetryDelay: TimeSpan.FromMilliseconds(1));

            // Full index pagination + trashed skip
            DriveIndex idx = await client.BuildFullIndexAsync("root");
            AssertEqual(1, idx.AllFiles.Count(), "Pagination loaded f1 and skipped trashed f2");
            AssertEqual("100", idx.StartPageToken, "Start page token saved");

            // Incremental changes.list
            DriveIndex updated = await client.UpdateIndexIncrementalAsync(idx);
            DriveIndexEntry dummy;
            AssertTrue(!updated.TryGetByPath("Run.txt", out dummy), "Removed file dropped");
            AssertTrue(updated.TryGetByPath("New.txt", out dummy), "Added file indexed");
            AssertEqual("105", updated.StartPageToken, "New start page token stored");

            string tmpDir = Path.Combine(Path.GetTempPath(), "sod_dl_" + Guid.NewGuid().ToString("N"));
            try
            {
                // 429 retry + ResourceKey header + MD5 check
                string destOk = Path.Combine(tmpDir, "ok.txt");
                await client.DownloadFileToPathAsync(new DriveIndexEntry
                {
                    FileId = "f_retry",
                    VirtualPath = "ok.txt",
                    ResourceKey = "rk1",
                    Md5Checksum = goodMd5
                }, destOk);
                AssertEqual(2, retryAttempts, "Retried once after 429");
                AssertEqual("hello-bve-drive", File.ReadAllText(destOk), "Downloaded content matches");

                // MD5 mismatch cleans up .part
                string destBad = Path.Combine(tmpDir, "bad.txt");
                bool md5Failed = false;
                try
                {
                    retryAttempts = 1; // return 200 directly
                    await client.DownloadFileToPathAsync(new DriveIndexEntry
                    {
                        FileId = "f_retry",
                        VirtualPath = "bad.txt",
                        ResourceKey = "rk1",
                        Md5Checksum = "00000000000000000000000000000000"
                    }, destBad);
                }
                catch (IOException) { md5Failed = true; }
                AssertTrue(md5Failed && !File.Exists(destBad) && !File.Exists(destBad + ".part"), "MD5 mismatch cleans .part");

                // Abuse block & acknowledgeAbuse retry
                bool abuseBlocked = false;
                try
                {
                    await client.DownloadFileToPathAsync(new DriveIndexEntry { FileId = "f_abuse", VirtualPath = "a.dll" }, Path.Combine(tmpDir, "a.dll"), false);
                }
                catch (AbusiveFileBlockedException) { abuseBlocked = true; }
                AssertTrue(abuseBlocked, "Abusive file blocked without ack");
                await client.DownloadFileToPathAsync(new DriveIndexEntry { FileId = "f_abuse", VirtualPath = "a.dll" }, Path.Combine(tmpDir, "a.dll"), true);
                AssertTrue(File.Exists(Path.Combine(tmpDir, "a.dll")), "Abusive file allowed with ack");

                // Quota exceeded
                bool quotaHit = false;
                try
                {
                    await client.DownloadFileToPathAsync(new DriveIndexEntry { FileId = "f_quota", VirtualPath = "q.bin" }, Path.Combine(tmpDir, "q.bin"));
                }
                catch (DriveQuotaExceededException) { quotaHit = true; }
                AssertTrue(quotaHit, "Quota exception surfaced");
            }
            finally
            {
                if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
            }
        }

        private static async Task TestDriveIncrementalRecursiveAnd410()
        {
            var tokenProvider = new StaticTokenProvider("tok");
            bool return410 = false;

            var handler = new MockHttpHandler(req =>
            {
                string url = req.RequestUri.ToString();
                if (url.Contains("/changes?pageToken=50"))
                {
                    if (return410)
                    {
                        return JsonResp(HttpStatusCode.Gone, "{\"error\":{\"code\":410,\"message\":\"Expired token\"}}");
                    }
                    return JsonResp(HttpStatusCode.OK,
                        "{\"newStartPageToken\":\"60\",\"changes\":[{\"fileId\":\"dirA\",\"file\":{\"id\":\"dirA\",\"name\":\"NewRoute\",\"mimeType\":\"" + DriveMimeTypes.Folder + "\",\"parents\":[\"root\"]}}]}");
                }
                if (url.Contains("/changes/startPageToken"))
                {
                    return JsonResp(HttpStatusCode.OK, "{\"startPageToken\":\"70\"}");
                }
                string unescaped = Uri.UnescapeDataString(url);
                if (unescaped.Contains("'dirA' in parents"))
                {
                    return JsonResp(HttpStatusCode.OK,
                        "{\"files\":[{\"id\":\"dirB\",\"name\":\"Sub\",\"mimeType\":\"" + DriveMimeTypes.Folder + "\",\"parents\":[\"dirA\"]}]}");
                }
                if (unescaped.Contains("'dirB' in parents"))
                {
                    return JsonResp(HttpStatusCode.OK,
                        "{\"files\":[{\"id\":\"leaf1\",\"name\":\"Deep.txt\",\"mimeType\":\"text/plain\",\"parents\":[\"dirB\"],\"size\":\"4\"}]}");
                }
                if (unescaped.Contains("'root' in parents") ||
                    (unescaped.Contains("trashed = false") && !unescaped.Contains(" in parents")))
                {
                    return JsonResp(HttpStatusCode.OK,
                        "{\"files\":[{\"id\":\"full1\",\"name\":\"Full.txt\",\"mimeType\":\"text/plain\",\"parents\":[\"root\"],\"size\":\"4\"}]}");
                }
                return JsonResp(HttpStatusCode.NotFound, "{\"error\":{\"code\":404,\"message\":\"Not found\"}}");
            });

            var client = new GoogleDriveApiClient(tokenProvider, new HttpClient(handler), maxRetries: 1, baseRetryDelay: TimeSpan.FromMilliseconds(1));
            var baseIdx = new DriveIndex(new DriveIndexData { RootFolderId = "root", StartPageToken = "50" });

            DriveIndex updated = await client.UpdateIndexIncrementalAsync(baseIdx);
            DriveIndexEntry leaf;
            AssertTrue(updated.TryGetByPath(@"NewRoute\Sub\Deep.txt", out leaf), "Recursive BFS found grandchild file");
            AssertEqual("60", updated.StartPageToken, "New start token saved");

            return410 = true;
            DriveIndex rebuilt = await client.UpdateIndexIncrementalAsync(baseIdx);
            DriveIndexEntry full;
            AssertTrue(rebuilt.TryGetByPath("Full.txt", out full), "410 fallback rebuilt full index");
            AssertEqual("70", rebuilt.StartPageToken, "Rebuilt token saved");
        }

        private static async Task TestDriveBulkIndex()
        {
            var tokenProvider = new StaticTokenProvider("tok");
            int bulkCalls = 0;
            int shortcutCrawlCalls = 0;
            int bfsCalls = 0;

            var handler = new MockHttpHandler(req =>
            {
                string url = req.RequestUri.ToString();
                string unescaped = Uri.UnescapeDataString(url);
                if (url.Contains("/changes/startPageToken"))
                {
                    return JsonResp(HttpStatusCode.OK, "{\"startPageToken\":\"200\"}");
                }
                if (unescaped.Contains("trashed = false") && !unescaped.Contains(" in parents"))
                {
                    bulkCalls++;
                    AssertTrue(url.Contains("spaces=drive"), "Bulk query uses spaces=drive");
                    AssertTrue(url.Contains("pageSize=1000"), "Bulk query uses pageSize=1000");
                    AssertTrue(!url.Contains("orderBy"), "Bulk query omits orderBy");
                    AssertTrue(!unescaped.Contains(",trashed,"), "Bulk fields omit redundant trashed");

                    if (!url.Contains("pageToken=pg2"))
                    {
                        return JsonResp(HttpStatusCode.OK,
                            "{\"nextPageToken\":\"pg2\",\"files\":[" +
                            "{\"id\":\"f_dir\",\"name\":\"中央西線\",\"mimeType\":\"" + DriveMimeTypes.Folder + "\",\"parents\":[\"root\"]}," +
                            "{\"id\":\"f_other\",\"name\":\"Outside.txt\",\"mimeType\":\"text/plain\",\"parents\":[\"otherRoot\"],\"size\":\"99\"}," +
                            "{\"id\":\"sc_in_bulk\",\"name\":\"SharedLine\",\"mimeType\":\"" + DriveMimeTypes.Shortcut + "\",\"parents\":[\"root\"],\"shortcutDetails\":{\"targetId\":\"ext_in_bulk\",\"targetMimeType\":\"" + DriveMimeTypes.Folder + "\"}}," +
                            "{\"id\":\"sc_missing\",\"name\":\"ExternalLink\",\"mimeType\":\"" + DriveMimeTypes.Shortcut + "\",\"parents\":[\"root\"],\"shortcutDetails\":{\"targetId\":\"ext_missing\",\"targetMimeType\":\"" + DriveMimeTypes.Folder + "\"}}" +
                            "]}");
                    }

                    return JsonResp(HttpStatusCode.OK,
                        "{\"files\":[" +
                        "{\"id\":\"f_run\",\"name\":\"Run.txt\",\"mimeType\":\"text/plain\",\"parents\":[\"f_dir\"],\"size\":\"123\",\"modifiedTime\":\"2026-12-01T00:00:00Z\",\"md5Checksum\":\"abc\"}," +
                        "{\"id\":\"f_ext_child\",\"name\":\"Shared.txt\",\"mimeType\":\"text/plain\",\"parents\":[\"ext_in_bulk\"],\"size\":\"50\"}" +
                        "]}");
                }
                if (unescaped.Contains("'ext_missing' in parents"))
                {
                    shortcutCrawlCalls++;
                    return JsonResp(HttpStatusCode.OK,
                        "{\"files\":[{\"id\":\"f_miss_child\",\"name\":\"Remote.txt\",\"mimeType\":\"text/plain\",\"parents\":[\"ext_missing\"],\"size\":\"77\"}]}");
                }
                if (unescaped.Contains("'root' in parents"))
                {
                    bfsCalls++;
                    return JsonResp(HttpStatusCode.OK,
                        "{\"files\":[{\"id\":\"bfs1\",\"name\":\"Bfs.txt\",\"mimeType\":\"text/plain\",\"parents\":[\"root\"],\"size\":\"10\"}]}");
                }
                return JsonResp(HttpStatusCode.NotFound, "{\"error\":{\"code\":404,\"message\":\"Not found: " + url + "\"}}");
            });

            var client = new GoogleDriveApiClient(tokenProvider, new HttpClient(handler), maxRetries: 1, baseRetryDelay: TimeSpan.FromMilliseconds(1));
            var reports = new List<IndexProgress>();
            DriveIndex idx = await client.BuildFullIndexAsync("root", new SyncProgress<IndexProgress>(p => reports.Add(p)));

            AssertEqual(2, bulkCalls, "Bulk scan paginated 2 calls");
            AssertEqual(1, shortcutCrawlCalls, "Missing external shortcut crawled once");
            AssertEqual(3, idx.FileCount, "3 files indexed (Run, Shared, Remote)");

            DriveIndexEntry e;
            AssertTrue(idx.TryGetByPath(@"中央西線\Run.txt", out e), "Nested Japanese path reconstructed");
            AssertTrue(idx.TryGetByPath(@"SharedLine\Shared.txt", out e), "Bulk shortcut target children attached");
            AssertTrue(idx.TryGetByPath(@"ExternalLink\Remote.txt", out e), "External missing shortcut fallback resolved");
            AssertTrue(!idx.TryGetByPath("Outside.txt", out e), "Unrelated Drive file excluded");
            AssertTrue(reports.Any(r => r.PagesFetched == 2 && r.TotalItemsSeen == 6), "Bulk progress reports pages and total items seen");

            // Explicit non-bulk fallback still works
            DriveIndex bfsIdx = await client.BuildFullIndexAsync("root", useBulkListing: false);
            AssertEqual(1, bfsCalls, "Explicit BFS fallback called");
            AssertTrue(bfsIdx.TryGetByPath("Bfs.txt", out e), "BFS fallback indexed Bfs.txt");
        }

        private static void TestDriveIndexBinaryStoreAndBfs()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "sod_idx_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var paths = new AppPaths(tempDir);
                var data = new DriveIndexData
                {
                    RootFolderId = "rootXYZ",
                    StartPageToken = "999",
                    LastSyncedUtc = "2026-12-26T06:00:00Z",
                    Entries = new List<DriveIndexEntry>
                    {
                        new DriveIndexEntry
                        {
                            FileId = "f1", Name = "特急しなの.txt", ParentId = "p1", VirtualPath = @"中央西線\特急しなの.txt",
                            MimeType = "text/plain", Size = 12345, ModifiedTimeUtc = "2026-12-20T00:00:00Z", Md5Checksum = "deadbeef", ResourceKey = "rkA"
                        },
                        new DriveIndexEntry
                        {
                            FileId = "sc1", Name = "LinkDir", ParentId = "rootXYZ", VirtualPath = "LinkDir",
                            MimeType = DriveMimeTypes.Shortcut, ShortcutTargetId = "tgtDir", ShortcutTargetMimeType = DriveMimeTypes.Folder
                        },
                        new DriveIndexEntry
                        {
                            FileId = "d1", Name = "Map.txt", ParentId = "p1", VirtualPath = @"foo\bar\sub\Map.txt",
                            MimeType = "text/plain", Size = 10, ModifiedTimeUtc = "2026-01-01T00:00:00Z"
                        },
                        new DriveIndexEntry
                        {
                            FileId = "d2", Name = "map.txt", ParentId = "p1", VirtualPath = @"foo\bar\sub\map.txt",
                            MimeType = "text/plain", Size = 20, ModifiedTimeUtc = "2026-05-01T00:00:00Z"
                        },
                        new DriveIndexEntry
                        {
                            FileId = "sib", Name = "Other.txt", ParentId = "p2", VirtualPath = @"foo\bar2\Other.txt",
                            MimeType = "text/plain", Size = 30
                        }
                    }
                };

                var original = new DriveIndex(data);
                var store = new DriveIndexStore(paths.IndexBinaryFile, paths.IndexFile);
                store.Save(original);
                AssertTrue(File.Exists(paths.IndexBinaryFile), "index.bin created");

                byte[] magic = File.ReadAllBytes(paths.IndexBinaryFile);
                AssertEqual((byte)'S', magic[0], "Binary magic byte 0");
                AssertEqual((byte)'O', magic[1], "Binary magic byte 1");
                AssertEqual((byte)'D', magic[2], "Binary magic byte 2");
                AssertEqual((byte)'I', magic[3], "Binary magic byte 3");

                DriveIndex loaded = store.Load();
                AssertEqual("rootXYZ", loaded.RootFolderId, "RootFolderId round-trip");
                AssertEqual("999", loaded.StartPageToken, "StartPageToken round-trip");
                AssertEqual(original.FileCount, loaded.FileCount, "FileCount round-trip");
                AssertEqual(1, loaded.DuplicateWarnings.Count, "DuplicateWarnings round-trip");

                DriveIndexEntry jp;
                AssertTrue(loaded.TryGetByPath(@"中央西線\特急しなの.txt", out jp), "Japanese path loaded");
                AssertEqual("deadbeef", jp.Md5Checksum, "MD5 round-trip");
                AssertEqual("rkA", jp.ResourceKey, "ResourceKey round-trip");

                DriveIndexEntry sc;
                AssertTrue(loaded.TryGetByPath("LinkDir", out sc), "Shortcut folder loaded");
                AssertTrue(sc.IsFolder && sc.IsShortcut, "Shortcut folder flags preserved");
                AssertEqual("tgtDir", sc.ShortcutTargetId, "ShortcutTargetId preserved");

                // BFS recursive lookup works even without explicit folder entries & enforces sibling boundary
                IList<DriveIndexEntry> underBar = loaded.GetFilesUnderFolder(@"foo\bar", recursive: true);
                AssertEqual(1, underBar.Count, "BFS found nested file under foo\\bar without explicit folder entry");
                AssertEqual(@"foo\bar\sub\map.txt", underBar[0].VirtualPath, "BFS selected winning duplicate entry");
                AssertNotContainsPath(underBar.Select(x => x.VirtualPath), @"foo\bar2\Other.txt", "BFS respects sibling prefix boundary");

                // Corrupt binary falls back to legacy JSON
                var jsonStore = new DriveIndexStore(paths.IndexFile);
                jsonStore.Save(original);
                File.WriteAllBytes(paths.IndexBinaryFile, new byte[] { 1, 2, 3, 4 });
                DriveIndex fallback = store.Load();
                AssertEqual("999", fallback.StartPageToken, "Corrupt binary fell back to legacy JSON");

                // Missing binary loads legacy JSON directly
                File.Delete(paths.IndexBinaryFile);
                DriveIndex jsonOnly = store.Load();
                AssertEqual(original.FileCount, jsonOnly.FileCount, "Missing binary fell back to legacy JSON");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        private static void TestDriveIndexScaleSmoke()
        {
            const int folderCount = 4000;
            const int filesPerFolder = 24;
            var entries = new List<DriveIndexEntry>(folderCount * (filesPerFolder + 1));

            for (int f = 0; f < folderCount; f++)
            {
                string folderPath = $"Group{f / 100}\\Line{f}";
                entries.Add(new DriveIndexEntry
                {
                    FileId = "dir_" + f,
                    Name = "Line" + f,
                    ParentId = "grp_" + (f / 100),
                    VirtualPath = folderPath,
                    MimeType = DriveMimeTypes.Folder
                });
                for (int i = 0; i < filesPerFolder; i++)
                {
                    entries.Add(new DriveIndexEntry
                    {
                        FileId = "f_" + f + "_" + i,
                        Name = "Asset" + i + ".png",
                        ParentId = "dir_" + f,
                        VirtualPath = folderPath + "\\Asset" + i + ".png",
                        MimeType = "image/png",
                        Size = 1024 + i,
                        ModifiedTimeUtc = "2026-12-01T00:00:00Z",
                        Md5Checksum = "0123456789abcdef0123456789abcdef"
                    });
                }
            }

            string tempDir = Path.Combine(Path.GetTempPath(), "sod_scale_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var paths = new AppPaths(tempDir);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var idx = new DriveIndex(new DriveIndexData { RootFolderId = "root", StartPageToken = "1", Entries = entries });
                long buildMs = sw.ElapsedMilliseconds;

                sw.Restart();
                var store = new DriveIndexStore(paths.IndexBinaryFile, paths.IndexFile);
                store.Save(idx);
                long saveMs = sw.ElapsedMilliseconds;

                sw.Restart();
                DriveIndex reloaded = store.Load();
                long loadMs = sw.ElapsedMilliseconds;

                sw.Restart();
                IList<DriveIndexEntry> sub = reloaded.GetFilesUnderFolder(@"Group12\Line1234", recursive: true);
                long bfsMs = sw.ElapsedMilliseconds;

                long fileBytes = new FileInfo(paths.IndexBinaryFile).Length;
                Console.WriteLine($"    [PERF] 100k items: build={buildMs}ms, save={saveMs}ms ({fileBytes / (1024.0 * 1024.0):0.0}MB), load={loadMs}ms, bfs={bfsMs}ms");

                AssertEqual(folderCount * filesPerFolder, reloaded.FileCount, "100k FileCount exact");
                AssertEqual(filesPerFolder, sub.Count, "100k BFS exact");
                AssertTrue(saveMs < 10000 && loadMs < 10000 && bfsMs < 500, "100k binary save/load/BFS stay fast");
            }
            finally
            {
                if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
            }
        }

        private sealed class SyncProgress<T> : IProgress<T>
        {
            private readonly Action<T> _callback;
            public SyncProgress(Action<T> callback) { _callback = callback; }
            public void Report(T value) { _callback(value); }
        }

        private static async Task TestScenarioFilteringAndHeaderVerification()
        {
            // Heuristic filter excludes real-world rolling-stock/panel/parameters/notch files
            string[] excluded =
            {
                @"shallowf\221\vehicle_a_4.txt",
                @"shallowf\221\vehicle_kn_8.txt",
                @"shallowf\225\connect\notch\notch5000.txt",
                @"shallowf\225\connect\parameters5000_8.txt",
                @"shallowf\225\connect\parameters_12.txt",
                @"shallowf\225\connect\vehicle5000_8.txt",
                @"shallowf\225\connect\vehicle_12.txt",
                @"shallowf\225\iz_hanwa\panel5000_122H.txt",
                @"!_ReadMe_KBARIMA_Night_!.txt",
                @"11P\Tobu-Noda\mapd_elec_TD24-TD17.txt",
                @"11P\Tobu-Noda\train1_exptd24.txt",
                @"Chuo\map_rapid.txt",
                @"Chuo\manuals\guide.txt",
                @"Chuo\はじめに.txt"
            };
            foreach (string path in excluded)
            {
                AssertTrue(!DriveIndex.IsLikelyScenarioCandidate(path), "Should exclude non-scenario: " + path);
            }

            string[] kept =
            {
                @"(ume)JR神戸線_快速_765T.txt",
                @"Chuo\Rapid_221.txt",
                @"Maple\Maple.txt",
                @"Route\Special.txt",
                @"shallowf\225_5000_Hanwa.txt"
            };
            foreach (string path in kept)
            {
                AssertTrue(DriveIndex.IsLikelyScenarioCandidate(path), "Should keep scenario candidate: " + path);
            }

            var rootIdx = new DriveIndex(new DriveIndexData
            {
                RootFolderId = "root",
                Entries = new List<DriveIndexEntry>
                {
                    new DriveIndexEntry { FileId = "r1", VirtualPath = @"(ume)JR神戸線_快速_765T.txt", Name = "(ume)JR神戸線_快速_765T.txt" },
                    new DriveIndexEntry { FileId = "r2", VirtualPath = @"!_ReadMe_KBARIMA_Night_!.txt", Name = "!_ReadMe_KBARIMA_Night_!.txt" },
                    new DriveIndexEntry { FileId = "s1", VirtualPath = @"11P\Tobu-Noda\SomeFile.txt", Name = "SomeFile.txt" },
                    new DriveIndexEntry { FileId = "p1", VirtualPath = @"Scenarios\Chuo.txt", Name = "Chuo.txt" }
                }
            });
            IList<DriveIndexEntry> directRoot = rootIdx.FindDirectScenarioCandidates("", filterKnownNonScenarios: true);
            AssertEqual(1, directRoot.Count, "Root-only mode keeps only root scenario candidate");
            AssertEqual(@"(ume)JR神戸線_快速_765T.txt", directRoot[0].VirtualPath, "Root-only kept exact scenario");
            IList<DriveIndexEntry> directScenarios = rootIdx.FindDirectScenarioCandidates("Scenarios", filterKnownNonScenarios: true);
            AssertEqual(1, directScenarios.Count, "Scenarios subfolder direct lookup works");
            AssertEqual(@"Scenarios\Chuo.txt", directScenarios[0].VirtualPath, "Scenarios direct lookup matched");

            // Header inspection: Shift-JIS, truncated UTF-8 BOM, prose mentioning BveTs Scenario, Vehicle header, empty
            Encoding sjis = Encoding.GetEncoding(932);
            byte[] sjisBytes = sjis.GetBytes(
                "BveTs Scenario 2.00:shift_jis\r\n" +
                "Title = 特急しなの1号\r\n" +
                "RouteTitle = 中央西線\r\n" +
                "VehicleTitle = 383系\r\n" +
                "Author = テスト作者\r\n" +
                "Image = Chuo\\thumb.png\r\n" +
                "Comment = 名古屋から塩尻へ向かう特急列車です。\r\n");
            ScenarioHeaderInfo sjisInfo = BveReferenceParser.InspectScenarioHeader(sjisBytes, isTruncated: false);
            AssertTrue(sjisInfo.IsScenario, "Shift-JIS scenario detected");
            AssertEqual("特急しなの1号", sjisInfo.Title, "Shift-JIS title");
            AssertEqual("中央西線", sjisInfo.RouteTitle, "Shift-JIS route title");
            AssertEqual("383系", sjisInfo.VehicleTitle, "Shift-JIS vehicle title");
            AssertEqual("テスト作者", sjisInfo.Author, "Shift-JIS author");
            AssertEqual(@"Chuo\thumb.png", sjisInfo.ImagePath, "Shift-JIS image path");
            AssertEqual("名古屋から塩尻へ向かう特急列車です。", sjisInfo.Comment, "Shift-JIS comment");

            byte[] utf8Full = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(
                Encoding.UTF8.GetBytes("BveTs Scenario 2.00:utf-8\nTitle = 阪和線快速\nRoute = Map.txt\nComment = あいうえお\n")).ToArray();
            byte[] utf8CutMidChar = utf8Full.Take(utf8Full.Length - 2).ToArray(); // cut inside trailing 'お' + '\n'
            ScenarioHeaderInfo utf8Info = BveReferenceParser.InspectScenarioHeader(utf8CutMidChar, isTruncated: true);
            AssertTrue(utf8Info.IsScenario, "Truncated UTF-8 scenario detected");
            AssertEqual("阪和線快速", utf8Info.Title, "Truncated UTF-8 title decoded cleanly");

            byte[] readmeMentioning = Encoding.UTF8.GetBytes("このフォルダは BveTs Scenario 2.00 形式です。\nBveTs Scenario 2.00\n");
            AssertTrue(!BveReferenceParser.InspectScenarioHeader(readmeMentioning).IsScenario, "ReadMe prose rejected");
            AssertTrue(!BveReferenceParser.InspectScenarioHeader(Encoding.UTF8.GetBytes("BveTs Vehicle 2.00\n")).IsScenario, "Vehicle header rejected");
            AssertTrue(!BveReferenceParser.InspectScenarioHeader(new byte[0]).IsScenario, "Empty file rejected");

            // API client: FindFileIdsByFullTextAsync and ReadHeaderBytesAsync (Range + 416)
            var handler = new MockHttpHandler(req =>
            {
                string url = req.RequestUri.ToString();
                string unescaped = Uri.UnescapeDataString(url);
                if (unescaped.Contains("fullText contains 'BveTs Scenario'"))
                {
                    AssertTrue(url.Contains("spaces=drive"), "fullText uses spaces=drive");
                    AssertTrue(!url.Contains("orderBy"), "fullText omits orderBy");
                    if (!url.Contains("pageToken=ft2"))
                    {
                        return JsonResp(HttpStatusCode.OK, "{\"nextPageToken\":\"ft2\",\"files\":[{\"id\":\"s1\"}]}");
                    }
                    return JsonResp(HttpStatusCode.OK, "{\"files\":[{\"id\":\"s2\"}]}");
                }
                if (url.Contains("/files/s1?alt=media"))
                {
                    AssertTrue(req.Headers.Range != null && req.Headers.Range.Ranges.First().To == 1535, "Range header requests 0-1535");
                    return new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent(sjisBytes) };
                }
                if (url.Contains("/files/empty?alt=media"))
                {
                    return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
                }
                return JsonResp(HttpStatusCode.NotFound, "{\"error\":{\"code\":404,\"message\":\"Not found\"}}");
            });

            var client = new GoogleDriveApiClient(new StaticTokenProvider("tok"), new HttpClient(handler), maxRetries: 1, baseRetryDelay: TimeSpan.FromMilliseconds(1));
            HashSet<string> ids = await client.FindFileIdsByFullTextAsync("BveTs Scenario");
            AssertEqual(2, ids.Count, "fullText paginated 2 IDs");
            AssertTrue(ids.Contains("s1") && ids.Contains("s2"), "fullText contains s1 and s2");

            HeaderReadResult hdr = await client.ReadHeaderBytesAsync(new DriveIndexEntry { FileId = "s1", Size = 5000 }, 1536);
            AssertTrue(hdr.IsTruncated, "Partial content with larger Size marked truncated");
            AssertTrue(BveReferenceParser.InspectScenarioHeader(hdr.Bytes, hdr.IsTruncated).IsScenario, "Range header parsed as scenario");

            HeaderReadResult emptyHdr = await client.ReadHeaderBytesAsync(new DriveIndexEntry { FileId = "empty", Size = 0 }, 1536);
            AssertEqual(0, emptyHdr.Bytes.Length, "416 returns empty header");

            // ScenarioHeaderStore persistence, v2 metadata fields, and fingerprint invalidation
            string cachePath = Path.Combine(Path.GetTempPath(), "sod_hdr_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var entry1 = new DriveIndexEntry { FileId = "s1", VirtualPath = @"Line\Run.txt", Size = 100, Md5Checksum = "m1", ModifiedTimeUtc = "2026-12-01T00:00:00Z" };
                var entry2 = new DriveIndexEntry { FileId = "v1", VirtualPath = @"Line\Veh.txt", Size = 200, Md5Checksum = "m2", ModifiedTimeUtc = "2026-12-01T00:00:00Z" };
                var idx = new DriveIndex(new DriveIndexData { RootFolderId = "root", Entries = new List<DriveIndexEntry> { entry1, entry2 } });

                var store = new ScenarioHeaderStore(cachePath);
                store.Upsert(entry1, sjisInfo);
                store.Upsert(entry2, new ScenarioHeaderInfo { IsScenario = false });
                store.Save();

                var reloaded = new ScenarioHeaderStore(cachePath);
                AssertEqual(1, reloaded.CountVerifiedScenarios(idx), "Reloaded store counts 1 verified scenario");
                AssertEqual(@"Line\Run.txt", reloaded.GetVerifiedScenarios(idx)[0].VirtualPath, "Verified scenario matches");
                ScenarioHeaderCacheEntry fullCached;
                AssertTrue(reloaded.TryGetValidFull(entry1, out fullCached), "v2 metadata marked full");
                AssertEqual("テスト作者", fullCached.Author, "Cached Author round-trip");
                AssertEqual(@"Chuo\thumb.png", fullCached.ImagePath, "Cached ImagePath round-trip");
                AssertEqual("名古屋から塩尻へ向かう特急列車です。", fullCached.Comment, "Cached Comment round-trip");

                // Legacy v1 entry stays visible via TryGetValid, but TryGetValidFull triggers refresh
                JsonFileStore.SaveAtomic(cachePath, new ScenarioHeaderCacheDatabase
                {
                    Entries = new List<ScenarioHeaderCacheEntry>
                    {
                        new ScenarioHeaderCacheEntry { FileId = "s1", Size = 100, Md5Checksum = "m1", ModifiedTimeUtc = "2026-12-01T00:00:00Z", IsScenario = true, Title = "OldV1", SchemaVersion = 0 }
                    }
                });
                var v1Reloaded = new ScenarioHeaderStore(cachePath);
                ScenarioHeaderCacheEntry v1Any;
                ScenarioHeaderCacheEntry v1Full;
                AssertTrue(v1Reloaded.TryGetValid(entry1, out v1Any), "Legacy v1 still readable");
                AssertTrue(!v1Reloaded.TryGetValidFull(entry1, out v1Full), "Legacy v1 triggers metadata refresh");

                entry1.Md5Checksum = "m1_changed";
                ScenarioHeaderCacheEntry cachedAfterChange;
                AssertTrue(!reloaded.TryGetValid(entry1, out cachedAfterChange), "Changed MD5 invalidates cached header");
            }
            finally
            {
                if (File.Exists(cachePath)) File.Delete(cachePath);
            }
        }

        private static async Task TestOrchestratorEndToEnd()
        {
            string tempBase = Path.Combine(Path.GetTempPath(), "sod_e2e_" + Guid.NewGuid().ToString("N"));
            string metaDir = Path.Combine(tempBase, "meta");
            string cacheRoot = Path.Combine(tempBase, "c");
            Directory.CreateDirectory(metaDir);

            try
            {
                var paths = new AppPaths(metaDir);
                var config = new AppConfig { CacheRootPath = cacheRoot, FreeSpaceMarginBytes = 0 };
                var ruleStore = new RuleStore(paths.RulesFile);
                var trustStore = new TrustStore(paths.TrustFile);
                var historyStore = new PlayHistoryStore(paths.HistoryFile);
                var cacheMgr = new SessionCacheManager(cacheRoot, paths.PendingDeleteFile);

                var rawFiles = new Dictionary<string, byte[]>
                {
                    { "sc", Encoding.UTF8.GetBytes("BveTs Scenario 2.00\nTitle = E2E\nRoute = Map.txt\nVehicle = Veh\\V.txt\n") },
                    { "map", Encoding.UTF8.GetBytes("BveTs Map 2.02\nStructure.Load('S.csv');\n") },
                    { "s", Encoding.UTF8.GetBytes("BveTs Structure List 2.00\n1, Box.csv\n") },
                    { "box", Encoding.UTF8.GetBytes("LoadTexture, Tex.png\n") },
                    { "tex", new byte[] { 10, 20, 30 } },
                    { "veh", Encoding.UTF8.GetBytes("BveTs Vehicle 2.00\nAts = Ats\\Test.dll\n") },
                    { "dll", new byte[] { 77, 90 } },
                    { "hidden", Encoding.UTF8.GetBytes("extra-cfg") }
                };

                var entries = rawFiles.Select(kv =>
                {
                    string vpath = kv.Key == "sc" ? @"Line\Run.txt"
                        : kv.Key == "map" ? @"Line\Map.txt"
                        : kv.Key == "s" ? @"Line\S.csv"
                        : kv.Key == "box" ? @"Line\Box.csv"
                        : kv.Key == "tex" ? @"Line\Tex.png"
                        : kv.Key == "veh" ? @"Line\Veh\V.txt"
                        : kv.Key == "dll" ? @"Line\Veh\Ats\Test.dll"
                        : @"Line\Veh\Extra\Hidden.ini";
                    return new DriveIndexEntry
                    {
                        FileId = kv.Key,
                        Name = BvePathNormalizer.GetFileName(vpath),
                        VirtualPath = vpath,
                        Size = kv.Value.Length,
                        Md5Checksum = ComputeMd5Hex(kv.Value),
                        ModifiedTimeUtc = "2026-12-01T00:00:00Z"
                    };
                }).ToList();

                var index = new DriveIndex(new DriveIndexData { RootFolderId = "root", Entries = entries });
                var reader = new MemoryContentReader(rawFiles);
                var downloader = new MemoryFileDownloader(rawFiles);
                var orch = new ScenarioSyncOrchestrator(config, index, reader, downloader, ruleStore, trustStore, historyStore, cacheMgr);

                DriveIndexEntry scEntry;
                index.TryGetByPath(@"Line\Run.txt", out scEntry);
                string session1 = cacheMgr.CreateSessionDirectory(9999, "9999_s1");

                ScenarioSyncPlan plan1 = await orch.PlanAsync(scEntry, session1, is64BitTarget: true);
                AssertTrue(plan1.RequiresSecurityPrompt, "New DLL requires security prompt");
                AssertTrue(!plan1.HasUpdatesSinceLastPlay, "First play has no prior history");

                orch.TrustFindings(plan1.ExecutableFindings);
                ScenarioSyncResult res1 = await orch.DownloadPlanAsync(plan1);
                AssertTrue(res1.ReusedPrefetchCount > 0, "Prefetched text files reused");
                AssertTrue(File.Exists(res1.ScenarioLocalPath), "Scenario materialized");
                AssertTrue(File.Exists(Path.Combine(session1, "Line", "Tex.png")), "Texture materialized");

                // Simulate post-play cache wipe + learned whole-vehicle rule
                ruleStore.UpsertWholeFolderRule(SyncRuleScope.VehicleFolder, @"Line\Veh", "test");
                AssertTrue(cacheMgr.DeleteSessionDirectory(session1), "Cache wiped after play");
                AssertTrue(!Directory.Exists(session1), "Session dir gone");

                // Modify DLL content -> must trigger re-warning AND update badge
                rawFiles["dll"] = new byte[] { 77, 90, 99 };
                entries.First(e => e.FileId == "dll").Md5Checksum = ComputeMd5Hex(rawFiles["dll"]);
                entries.First(e => e.FileId == "dll").Size = rawFiles["dll"].Length;
                index.RebuildLookup();

                string session2 = cacheMgr.CreateSessionDirectory(9999, "9999_s2");
                ScenarioSyncPlan plan2 = await orch.PlanAsync(scEntry, session2, is64BitTarget: true);
                AssertTrue(plan2.HasUpdatesSinceLastPlay, "Update detected after DLL changed");
                AssertTrue(plan2.RequiresSecurityPrompt, "Modified DLL forces re-warning");
                AssertContainsPath(plan2.Resolution.PlannedFiles.Select(f => f.VirtualPath), @"Line\Veh\Extra\Hidden.ini", "Learned rule survives cache deletion");
            }
            finally
            {
                if (Directory.Exists(tempBase)) Directory.Delete(tempBase, true);
            }
        }

        private static void TestHelperProtocol()
        {
            var parsed = HelperCommandArgs.Parse(new[]
            {
                "--owner-pid", "1234",
                "--session-id", "1234_abcd",
                "--is64", "false",
                "--result-file", @"C:\tmp\r.json",
                "--resync-scenario-path", @"Scenarios\Line\Run.txt",
                "--resync-mode", "vehicle"
            });
            AssertEqual(1234, parsed.OwnerPid, "OwnerPid");
            AssertEqual("1234_abcd", parsed.SessionId, "SessionId");
            AssertTrue(!parsed.Is64BitTarget, "Is64");
            AssertEqual("vehicle", parsed.ResyncMode, "ResyncMode");

            var msg = new HelperResultMessage
            {
                Status = HelperResultStatus.OpenScenario,
                ScenarioLocalPath = @"C:\BveSoD\c\1234\路線.txt",
                VehicleFolderPaths = new List<string> { @"Scenarios\Veh" }
            };
            string json = JsonFileStore.Serialize(msg);
            var round = JsonFileStore.Deserialize<HelperResultMessage>(json);
            AssertEqual(msg.ScenarioLocalPath, round.ScenarioLocalPath, "JSON round-trip Japanese path");
        }

        private static HttpResponseMessage JsonResp(HttpStatusCode code, string json)
        {
            return new HttpResponseMessage(code)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }

        private static string ComputeMd5Hex(byte[] data)
        {
            using (var md5 = MD5.Create())
            {
                byte[] hash = md5.ComputeHash(data);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private sealed class StaticTokenProvider : IAccessTokenProvider
        {
            private readonly string _token;
            public StaticTokenProvider(string token) { _token = token; }
            public Task<string> GetValidAccessTokenAsync(CancellationToken ct) => Task.FromResult(_token);
        }

        private sealed class TestXorProtector : ITokenProtector
        {
            public byte[] Protect(byte[] plainBytes) => plainBytes.Select(b => (byte)(b ^ 0x5A)).ToArray();
            public byte[] Unprotect(byte[] protectedBytes) => protectedBytes.Select(b => (byte)(b ^ 0x5A)).ToArray();
        }

        private sealed class MemoryContentReader : IDriveContentReader
        {
            private readonly Dictionary<string, byte[]> _files;
            public MemoryContentReader(Dictionary<string, byte[]> files) { _files = files; }
            public Task<byte[]> ReadBytesAsync(DriveIndexEntry entry, CancellationToken cancellationToken)
            {
                byte[] bytes;
                if (!_files.TryGetValue(entry.EffectiveFileId, out bytes))
                {
                    throw new FileNotFoundException("Mock file missing: " + entry.EffectiveFileId);
                }
                return Task.FromResult(bytes);
            }
        }

        private sealed class MemoryFileDownloader : IFileDownloader
        {
            private readonly Dictionary<string, byte[]> _files;
            public MemoryFileDownloader(Dictionary<string, byte[]> files) { _files = files; }
            public Task DownloadFileToPathAsync(DriveIndexEntry entry, string destinationPath, bool acknowledgeAbuse, CancellationToken cancellationToken)
            {
                string dir = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllBytes(destinationPath, _files[entry.EffectiveFileId]);
                return Task.CompletedTask;
            }
        }

        private sealed class MockHttpHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
            public MockHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) { _responder = responder; }
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                return Task.FromResult(_responder(request));
            }
        }
    }
}
