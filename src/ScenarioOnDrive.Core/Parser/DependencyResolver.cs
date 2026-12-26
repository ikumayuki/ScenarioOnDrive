using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ScenarioOnDrive.Core.Index;
using ScenarioOnDrive.Core.Paths;
using ScenarioOnDrive.Core.Storage;
using ScenarioOnDrive.Core.Text;

namespace ScenarioOnDrive.Core.Parser
{
    public interface IDriveContentReader
    {
        Task<byte[]> ReadBytesAsync(DriveIndexEntry entry, CancellationToken cancellationToken);
    }

    public sealed class UnresolvedReferenceInfo
    {
        public string SourceFile { get; set; } = string.Empty;
        public string RawReference { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
    }

    public sealed class DependencyResolutionResult
    {
        public DriveIndexEntry ScenarioEntry { get; set; }
        public string ScenarioTitle { get; set; } = string.Empty;
        public string RouteFolderPath { get; set; } = string.Empty;
        public List<string> VehicleFolderPaths { get; set; } = new List<string>();
        public List<DriveIndexEntry> PlannedFiles { get; set; } = new List<DriveIndexEntry>();
        public List<UnresolvedReferenceInfo> UnresolvedReferences { get; set; } = new List<UnresolvedReferenceInfo>();
        public List<string> Warnings { get; set; } = new List<string>();
        public Dictionary<string, byte[]> PrefetchedTextBytes { get; } = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        public long TotalPlannedBytes => PlannedFiles.Sum(f => Math.Max(0L, f.Size));
    }

    public sealed class DependencyResolveProgress
    {
        public int CompletedReads { get; set; }
        public int DiscoveredReads { get; set; }
        public int PlannedFiles { get; set; }
        public string CurrentFile { get; set; } = string.Empty;
    }

    public sealed class DependencyResolverOptions
    {
        public bool Is64BitTarget { get; set; } = true;
        public bool DownloadBothPluginArchitectures { get; set; } = false;
        public int MaxAutoSyncFolderFiles { get; set; } = 500;
        public long MaxAutoSyncFolderBytes { get; set; } = 256L * 1024 * 1024;
        public int MaxConcurrentReads { get; set; } = 12;
        public long MaxPrefetchCacheBytes { get; set; } = 128L * 1024 * 1024;
        public long MaxSinglePrefetchBytes { get; set; } = 4L * 1024 * 1024;
        public bool ForceWholeVehicleFolders { get; set; } = false;
        public bool ForceWholeRouteFolder { get; set; } = false;
        public int MaxParseDepth { get; set; } = 32;
    }

    /// <summary>
    /// Walks the BVE5/6 dependency graph starting from a Scenario entry in DriveIndex,
    /// fetching text/XML/model files in parallel batches to build the exact download manifest.
    /// Applies plugin folder guards, RichLoad conventions, and persisted learned rules.
    /// </summary>
    public sealed class DependencyResolver
    {
        private static readonly HashSet<string> DedicatedPluginFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ats", "ats32", "ats64", "c-ats", "plugin", "plugins", "bveexplugins", "atsexplugins",
            "mapplugins", "vehicleplugins", "detailmanager", "modules"
        };

        private static readonly HashSet<string> SidecarConfigExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".dll", ".txt", ".ini", ".xml", ".json", ".nut", ".cfg", ".config"
        };

        private readonly DriveIndex _index;
        private readonly IDriveContentReader _reader;
        private readonly RuleStore _ruleStore;

        public DependencyResolver(DriveIndex index, IDriveContentReader reader, RuleStore ruleStore = null)
        {
            _index = index ?? throw new ArgumentNullException(nameof(index));
            _reader = reader ?? throw new ArgumentNullException(nameof(reader));
            _ruleStore = ruleStore;
        }

        private sealed class ResolveState
        {
            public readonly object Sync = new object();
            public int DiscoveredReads;
            public int CompletedReads;
            public long TotalCachedBytes;
            public int PlannedCountSnapshot;
            public IProgress<DependencyResolveProgress> Progress;
            public DependencyResolverOptions Options;
            public int MaxConcurrency;
            public HashSet<string> VehicleFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        private sealed class ModelParseOutcome
        {
            public DriveIndexEntry Entry;
            public bool IsBinary;
            public bool IsCompressed;
            public bool Failed;
            public string ErrorMessage;
            public List<string> Textures = new List<string>();
        }

        public async Task<DependencyResolutionResult> ResolveAsync(
            DriveIndexEntry scenarioEntry,
            DependencyResolverOptions options,
            CancellationToken cancellationToken = default(CancellationToken),
            IProgress<DependencyResolveProgress> progress = null)
        {
            if (scenarioEntry == null) throw new ArgumentNullException(nameof(scenarioEntry));
            options = options ?? new DependencyResolverOptions();

            var result = new DependencyResolutionResult
            {
                ScenarioEntry = scenarioEntry
            };

            var state = new ResolveState
            {
                Progress = progress,
                Options = options,
                MaxConcurrency = Math.Max(1, Math.Min(16, options.MaxConcurrentReads))
            };

            var plannedByPath = new Dictionary<string, DriveIndexEntry>(StringComparer.OrdinalIgnoreCase);
            var parsedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var syncedPluginFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var vehicleFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            Action<DriveIndexEntry> addFile = entry =>
            {
                if (entry == null || entry.IsFolder) return;
                DriveIndexEntry resolved = _index.ResolveShortcut(entry);
                if (resolved == null)
                {
                    result.Warnings.Add("Circular Drive shortcut detected: " + entry.VirtualPath);
                    return;
                }
                if (!plannedByPath.ContainsKey(entry.VirtualPath))
                {
                    // Keep the referencing virtualPath so local relative paths remain exact,
                    // while downloading from the resolved target's EffectiveFileId.
                    plannedByPath[entry.VirtualPath] = CreateEffectiveCopy(entry, resolved);
                    Volatile.Write(ref state.PlannedCountSnapshot, plannedByPath.Count);
                }
            };

            addFile(scenarioEntry);

            Interlocked.Increment(ref state.DiscoveredReads);
            byte[] scenarioBytes = await ReadAndCacheAsync(scenarioEntry, result, state, cancellationToken).ConfigureAwait(false);
            ParsedScenarioFile scenario = BveReferenceParser.ParseScenario(BveEncodingDetector.Decode(scenarioBytes).Text);
            result.ScenarioTitle = !string.IsNullOrWhiteSpace(scenario.Title)
                ? scenario.Title
                : BvePathNormalizer.GetFileNameWithoutExtension(scenarioEntry.VirtualPath);

            // Scenario image
            foreach (string img in scenario.Images)
            {
                TryAddRelative(scenarioEntry.VirtualPath, img, "Scenario.Image", addFile, result);
            }

            // Resolve top-level Route and Vehicle targets and prefetch them together in parallel.
            var routeEntries = new List<DriveIndexEntry>();
            foreach (string routeRel in scenario.Routes)
            {
                DriveIndexEntry mapEntry;
                if (TryResolveEntry(scenarioEntry.VirtualPath, routeRel, "Scenario.Route", result, out mapEntry))
                {
                    routeEntries.Add(mapEntry);
                }
            }

            var vehicleEntries = new List<DriveIndexEntry>();
            foreach (string vehRel in scenario.Vehicles)
            {
                DriveIndexEntry vehEntry;
                if (TryResolveEntry(scenarioEntry.VirtualPath, vehRel, "Scenario.Vehicle", result, out vehEntry))
                {
                    vehicleEntries.Add(vehEntry);
                    string vehDir = BvePathNormalizer.GetDirectoryName(vehEntry.VirtualPath);
                    if (!string.IsNullOrEmpty(vehDir))
                    {
                        vehicleFolders.Add(vehDir);
                        state.VehicleFolders.Add(vehDir);
                    }
                }
            }

            var topBatch = new List<DriveIndexEntry>(routeEntries.Count + vehicleEntries.Count);
            topBatch.AddRange(routeEntries);
            topBatch.AddRange(vehicleEntries);
            await PrefetchBatchAsync(topBatch, result, state, cancellationToken).ConfigureAwait(false);

            // Route maps
            foreach (DriveIndexEntry mapEntry in routeEntries)
            {
                if (string.IsNullOrEmpty(result.RouteFolderPath))
                {
                    result.RouteFolderPath = BvePathNormalizer.GetDirectoryName(mapEntry.VirtualPath);
                }
                var mapVariables = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                await ProcessMapAsync(mapEntry, mapEntry.VirtualPath, 0, options, result, state, mapVariables, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
            }

            // Vehicles
            foreach (DriveIndexEntry vehEntry in vehicleEntries)
            {
                await ProcessVehicleAsync(vehEntry, options, result, state, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
            }

            result.VehicleFolderPaths = vehicleFolders.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

            // RichLoad convention: Scenarios\BveEx.RichLoad\<ScenarioNameWithoutExt>.xml
            await ProcessRichLoadConventionAsync(scenarioEntry, result, state, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);

            // Learned override rules (persisted even when real-file cache is deleted every play)
            if (_ruleStore != null)
            {
                IList<SyncOverrideRule> rules = _ruleStore.GetMatchingRules(
                    scenarioEntry.VirtualPath, result.VehicleFolderPaths, result.RouteFolderPath);
                foreach (SyncOverrideRule rule in rules)
                {
                    if (rule.SyncWholeTargetFolder)
                    {
                        if (rule.Scope == SyncRuleScope.VehicleFolder && !string.IsNullOrEmpty(rule.TargetKey))
                        {
                            AddFolderRecursively(rule.TargetKey, addFile, result, "LearnedRule.VehicleFolder");
                        }
                        else if (rule.Scope == SyncRuleScope.RouteFolder && !string.IsNullOrEmpty(rule.TargetKey))
                        {
                            AddFolderRecursively(rule.TargetKey, addFile, result, "LearnedRule.RouteFolder");
                        }
                    }

                    foreach (string extraFolder in rule.ExtraFolders ?? new List<string>())
                    {
                        AddFolderRecursively(extraFolder, addFile, result, "LearnedRule.ExtraFolder");
                    }
                    foreach (string extraFile in rule.ExtraFiles ?? new List<string>())
                    {
                        DriveIndexEntry fileEntry;
                        if (_index.TryGetByPath(extraFile, out fileEntry) && !fileEntry.IsFolder)
                        {
                            addFile(fileEntry);
                        }
                        else
                        {
                            result.UnresolvedReferences.Add(new UnresolvedReferenceInfo
                            {
                                SourceFile = "Rule:" + rule.TargetKey,
                                RawReference = extraFile,
                                Reason = "Learned rule file not found in Drive index."
                            });
                        }
                    }
                }
            }

            // Explicit manual full-folder sync overrides
            if (options.ForceWholeVehicleFolders)
            {
                foreach (string vehDir in result.VehicleFolderPaths)
                {
                    AddFolderRecursively(vehDir, addFile, result, "Manual.WholeVehicleFolder");
                }
            }
            if (options.ForceWholeRouteFolder && !string.IsNullOrEmpty(result.RouteFolderPath))
            {
                AddFolderRecursively(result.RouteFolderPath, addFile, result, "Manual.WholeRouteFolder");
            }

            result.PlannedFiles = plannedByPath.Values
                .OrderBy(f => f.VirtualPath, StringComparer.OrdinalIgnoreCase)
                .ToList();

            return result;
        }

        private async Task ProcessMapAsync(
            DriveIndexEntry mapEntry,
            string rootMapPath,
            int depth,
            DependencyResolverOptions options,
            DependencyResolutionResult result,
            ResolveState state,
            Dictionary<string, string> mapVariables,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            HashSet<string> syncedPluginFolders,
            CancellationToken cancellationToken)
        {
            if (depth > options.MaxParseDepth || !parsedFiles.Add(mapEntry.VirtualPath))
            {
                return;
            }
            addFile(mapEntry);

            byte[] bytes = await ReadAndCacheAsync(mapEntry, result, state, cancellationToken).ConfigureAwait(false);
            string text = BveEncodingDetector.Decode(bytes).Text;
            IList<ParsedMapStatement> stmts = BveReferenceParser.ParseMapStatements(text);

            // Pass 1: discover statically resolvable targets using a snapshot of variables so we can prefetch in parallel
            // without polluting UnresolvedReferences or mutating live variable scope out of order.
            var previewVars = new Dictionary<string, string>(mapVariables, StringComparer.OrdinalIgnoreCase);
            var toPrefetch = new List<DriveIndexEntry>();

            foreach (ParsedMapStatement stmt in stmts)
            {
                if (stmt.IsVariableAssignment)
                {
                    string previewVal;
                    if (BveReferenceParser.TryEvaluateMapExpression(stmt.Expression, previewVars, out previewVal))
                    {
                        previewVars[stmt.VariableName] = previewVal;
                    }
                    else
                    {
                        previewVars.Remove(stmt.VariableName);
                    }
                    continue;
                }

                string previewPath;
                if (!BveReferenceParser.TryEvaluateMapExpression(stmt.Expression, previewVars, out previewPath))
                {
                    continue;
                }

                DriveIndexEntry previewTarget;
                if (!TryResolveMapExisting(rootMapPath, mapEntry.VirtualPath, previewPath, out previewTarget) ||
                    parsedFiles.Contains(previewTarget.VirtualPath))
                {
                    continue;
                }

                string kindLower = stmt.Kind.ToLowerInvariant();
                if (kindLower == "include" ||
                    kindLower == "structure.load" ||
                    kindLower == "sound.load" ||
                    kindLower == "sound3d.load" ||
                    kindLower.EndsWith("mapplugin.load"))
                {
                    toPrefetch.Add(previewTarget);
                }
                else if (kindLower == "train.add" || kindLower == "train.load")
                {
                    string ext = BvePathNormalizer.GetExtension(previewTarget.VirtualPath);
                    if (ext == ".txt" || ext == ".csv")
                    {
                        toPrefetch.Add(previewTarget);
                    }
                }
            }

            if (toPrefetch.Count > 0)
            {
                await PrefetchBatchAsync(toPrefetch, result, state, cancellationToken).ConfigureAwait(false);
            }

            // Pass 2: execute statements in exact order against the live shared variable dictionary so
            // variables defined before or inside included maps propagate in both directions.
            foreach (ParsedMapStatement stmt in stmts)
            {
                if (stmt.IsVariableAssignment)
                {
                    string val;
                    if (BveReferenceParser.TryEvaluateMapExpression(stmt.Expression, mapVariables, out val))
                    {
                        mapVariables[stmt.VariableName] = val;
                    }
                    else
                    {
                        mapVariables.Remove(stmt.VariableName);
                    }
                    continue;
                }

                string rawPath;
                if (!BveReferenceParser.TryEvaluateMapExpression(stmt.Expression, mapVariables, out rawPath))
                {
                    result.UnresolvedReferences.Add(new UnresolvedReferenceInfo
                    {
                        SourceFile = mapEntry.VirtualPath,
                        RawReference = stmt.Expression,
                        Reason = $"Dynamic expression in {stmt.Kind} could not be statically resolved."
                    });
                    continue;
                }

                DriveIndexEntry target;
                if (!TryResolveMapEntry(rootMapPath, mapEntry.VirtualPath, rawPath, stmt.Kind, result, out target))
                {
                    continue;
                }

                string kindLower = stmt.Kind.ToLowerInvariant();
                if (kindLower == "include")
                {
                    await ProcessMapAsync(target, rootMapPath, depth + 1, options, result, state, mapVariables, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
                }
                else if (kindLower == "structure.load")
                {
                    await ProcessStructureListAsync(target, result, state, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);
                }
                else if (kindLower == "sound.load" || kindLower == "sound3d.load")
                {
                    await ProcessSoundListAsync(target, result, state, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);
                }
                else if (kindLower == "train.add" || kindLower == "train.load")
                {
                    await ProcessOtherTrainAsync(target, result, state, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);
                }
                else if (kindLower.EndsWith("mapplugin.load"))
                {
                    await ProcessPluginXmlAsync(target, options, result, state, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
                }
                else if (kindLower.EndsWith("mapplugin.loadassembly"))
                {
                    await ProcessPluginDllAsync(target, options, result, state, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // Station.Load, Signal.Load, Beacon.Load, etc.
                    addFile(target);
                }
            }
        }

        private async Task ProcessStructureListAsync(
            DriveIndexEntry listEntry,
            DependencyResolutionResult result,
            ResolveState state,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(listEntry.VirtualPath)) return;
            addFile(listEntry);

            byte[] bytes = await ReadAndCacheAsync(listEntry, result, state, cancellationToken).ConfigureAwait(false);
            IList<string> modelPaths = BveReferenceParser.ParseKeyPathList(BveEncodingDetector.Decode(bytes).Text);

            var modelsToParse = new List<DriveIndexEntry>();
            foreach (string rel in modelPaths)
            {
                DriveIndexEntry modelEntry;
                if (!TryResolveEntry(listEntry.VirtualPath, rel, "StructureList", result, out modelEntry))
                {
                    continue;
                }
                if (!parsedFiles.Add(modelEntry.VirtualPath))
                {
                    continue;
                }
                addFile(modelEntry);

                string ext = BvePathNormalizer.GetExtension(modelEntry.VirtualPath);
                if (ext == ".x" || ext == ".csv" || ext == ".b3d")
                {
                    modelsToParse.Add(modelEntry);
                }
            }

            if (modelsToParse.Count > 0)
            {
                await ProcessModelsParallelAsync(modelsToParse, result, state, addFile, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task ProcessSoundListAsync(
            DriveIndexEntry listEntry,
            DependencyResolutionResult result,
            ResolveState state,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(listEntry.VirtualPath)) return;
            addFile(listEntry);

            byte[] bytes = await ReadAndCacheAsync(listEntry, result, state, cancellationToken).ConfigureAwait(false);
            foreach (string rel in BveReferenceParser.ParseKeyPathList(BveEncodingDetector.Decode(bytes).Text))
            {
                TryAddRelative(listEntry.VirtualPath, rel, "SoundList", addFile, result);
            }
        }

        private async Task ProcessOtherTrainAsync(
            DriveIndexEntry trainEntry,
            DependencyResolutionResult result,
            ResolveState state,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(trainEntry.VirtualPath)) return;
            addFile(trainEntry);

            string ext = BvePathNormalizer.GetExtension(trainEntry.VirtualPath);
            if (ext != ".txt" && ext != ".csv")
            {
                return;
            }

            byte[] bytes = await ReadAndCacheAsync(trainEntry, result, state, cancellationToken).ConfigureAwait(false);
            string text = BveEncodingDetector.Decode(bytes).Text;
            if (text.TrimStart().StartsWith("BveTs Train", StringComparison.OrdinalIgnoreCase))
            {
                // BveTs Train files reference Structure/Sound3D keys already loaded by Map.txt.
                return;
            }

            var modelsToParse = new List<DriveIndexEntry>();
            foreach (string lineRef in BveReferenceParser.ParseKeyPathList(text))
            {
                string refExt = BvePathNormalizer.GetExtension(lineRef);
                if (refExt == ".x" || refExt == ".csv" || refExt == ".b3d")
                {
                    DriveIndexEntry modelEntry;
                    if (TryResolveEntry(trainEntry.VirtualPath, lineRef, "Train.Model", result, out modelEntry) &&
                        parsedFiles.Add(modelEntry.VirtualPath))
                    {
                        addFile(modelEntry);
                        modelsToParse.Add(modelEntry);
                    }
                }
                else if (!string.IsNullOrEmpty(refExt))
                {
                    TryAddRelative(trainEntry.VirtualPath, lineRef, "Train.Asset", addFile, result);
                }
            }

            if (modelsToParse.Count > 0)
            {
                await ProcessModelsParallelAsync(modelsToParse, result, state, addFile, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task ProcessVehicleAsync(
            DriveIndexEntry vehEntry,
            DependencyResolverOptions options,
            DependencyResolutionResult result,
            ResolveState state,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            HashSet<string> syncedPluginFolders,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(vehEntry.VirtualPath)) return;
            addFile(vehEntry);

            byte[] bytes = await ReadAndCacheAsync(vehEntry, result, state, cancellationToken).ConfigureAwait(false);
            ParsedVehicleFile veh = BveReferenceParser.ParseVehicle(BveEncodingDetector.Decode(bytes).Text);

            var perfEntries = new List<DriveIndexEntry>();
            foreach (string rel in veh.PerformanceCurves)
            {
                DriveIndexEntry perfEntry;
                if (TryResolveEntry(vehEntry.VirtualPath, rel, "Vehicle.PerformanceCurve", result, out perfEntry))
                {
                    perfEntries.Add(perfEntry);
                }
            }
            foreach (string rel in veh.Parameters)
                TryAddRelative(vehEntry.VirtualPath, rel, "Vehicle.Parameters", addFile, result);

            var panelEntries = new List<DriveIndexEntry>();
            foreach (string rel in veh.Panels)
            {
                DriveIndexEntry panelEntry;
                if (TryResolveEntry(vehEntry.VirtualPath, rel, "Vehicle.Panel", result, out panelEntry))
                {
                    panelEntries.Add(panelEntry);
                }
            }

            var soundEntries = new List<DriveIndexEntry>();
            foreach (string rel in veh.Sounds)
            {
                DriveIndexEntry soundEntry;
                if (TryResolveEntry(vehEntry.VirtualPath, rel, "Vehicle.Sound", result, out soundEntry))
                {
                    soundEntries.Add(soundEntry);
                }
            }

            var motorNoiseEntries = new List<DriveIndexEntry>();
            foreach (string rel in veh.MotorNoise)
            {
                DriveIndexEntry mnEntry;
                if (TryResolveEntry(vehEntry.VirtualPath, rel, "Vehicle.MotorNoise", result, out mnEntry))
                {
                    motorNoiseEntries.Add(mnEntry);
                }
            }

            string vehDir = BvePathNormalizer.GetDirectoryName(vehEntry.VirtualPath);
            string vehStem = BvePathNormalizer.GetFileNameWithoutExtension(vehEntry.VirtualPath);
            string[] xmlCandidates =
            {
                BvePathNormalizer.Combine(vehDir, vehStem + ".VehiclePluginUsing.xml"),
                BvePathNormalizer.Combine(vehDir, "VehiclePluginUsing.xml"),
                BvePathNormalizer.Combine(vehDir, "BveExPlugins\\VehiclePluginUsing.xml"),
                BvePathNormalizer.Combine(vehDir, "AtsExPlugins\\VehiclePluginUsing.xml")
            };
            var xmlEntries = new List<DriveIndexEntry>();
            foreach (string candidate in xmlCandidates)
            {
                DriveIndexEntry xmlEntry;
                if (_index.TryGetByPath(candidate, out xmlEntry) && !xmlEntry.IsFolder)
                {
                    xmlEntries.Add(xmlEntry);
                }
            }

            var vehBatch = new List<DriveIndexEntry>(perfEntries.Count + panelEntries.Count + soundEntries.Count + motorNoiseEntries.Count + xmlEntries.Count);
            vehBatch.AddRange(perfEntries);
            vehBatch.AddRange(panelEntries);
            vehBatch.AddRange(soundEntries);
            vehBatch.AddRange(motorNoiseEntries);
            vehBatch.AddRange(xmlEntries);
            if (vehBatch.Count > 0)
            {
                await PrefetchBatchAsync(vehBatch, result, state, cancellationToken).ConfigureAwait(false);
            }

            foreach (DriveIndexEntry perfEntry in perfEntries)
            {
                await ProcessPerformanceCurveAsync(perfEntry, result, state, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);
            }

            foreach (DriveIndexEntry panelEntry in panelEntries)
            {
                await ProcessPanelAsync(panelEntry, result, state, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);
            }

            foreach (DriveIndexEntry soundEntry in soundEntries)
            {
                await ProcessVehicleSoundAsync(soundEntry, result, state, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);
            }

            foreach (DriveIndexEntry mnEntry in motorNoiseEntries)
            {
                await ProcessMotorNoiseAsync(mnEntry, result, state, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);
            }

            var atsTargets = new List<string>(veh.AtsAny);
            if (options.DownloadBothPluginArchitectures)
            {
                atsTargets.AddRange(veh.Ats32);
                atsTargets.AddRange(veh.Ats64);
            }
            else if (options.Is64BitTarget)
            {
                atsTargets.AddRange(veh.Ats64);
            }
            else
            {
                atsTargets.AddRange(veh.Ats32);
            }

            foreach (string rel in atsTargets)
            {
                DriveIndexEntry dllEntry;
                if (TryResolveEntry(vehEntry.VirtualPath, rel, "Vehicle.Ats", result, out dllEntry))
                {
                    await ProcessPluginDllAsync(dllEntry, options, result, state, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
                }
            }

            foreach (DriveIndexEntry xmlEntry in xmlEntries)
            {
                await ProcessPluginXmlAsync(xmlEntry, options, result, state, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task ProcessPerformanceCurveAsync(
            DriveIndexEntry perfEntry,
            DependencyResolutionResult result,
            ResolveState state,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(perfEntry.VirtualPath)) return;
            addFile(perfEntry);

            byte[] bytes = await ReadAndCacheAsync(perfEntry, result, state, cancellationToken).ConfigureAwait(false);
            foreach (string rel in BveReferenceParser.ParsePerformanceCurveConfig(BveEncodingDetector.Decode(bytes).Text))
            {
                TryAddRelative(perfEntry.VirtualPath, rel, "Vehicle.PerformanceCurveTable", addFile, result);
            }
        }

        private async Task ProcessPanelAsync(
            DriveIndexEntry panelEntry,
            DependencyResolutionResult result,
            ResolveState state,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(panelEntry.VirtualPath)) return;
            addFile(panelEntry);

            byte[] bytes = await ReadAndCacheAsync(panelEntry, result, state, cancellationToken).ConfigureAwait(false);
            foreach (string rel in BveReferenceParser.ParsePanelConfig(BveEncodingDetector.Decode(bytes).Text))
            {
                TryAddRelative(panelEntry.VirtualPath, rel, "Panel.Image", addFile, result);
            }
        }

        private async Task ProcessVehicleSoundAsync(
            DriveIndexEntry soundEntry,
            DependencyResolutionResult result,
            ResolveState state,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(soundEntry.VirtualPath)) return;
            addFile(soundEntry);

            byte[] bytes = await ReadAndCacheAsync(soundEntry, result, state, cancellationToken).ConfigureAwait(false);
            foreach (string rel in BveReferenceParser.ParseVehicleSoundConfig(BveEncodingDetector.Decode(bytes).Text))
            {
                TryAddRelative(soundEntry.VirtualPath, rel, "Vehicle.SoundAsset", addFile, result);
            }
        }

        private async Task ProcessMotorNoiseAsync(
            DriveIndexEntry motorNoiseEntry,
            DependencyResolutionResult result,
            ResolveState state,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(motorNoiseEntry.VirtualPath)) return;
            addFile(motorNoiseEntry);

            byte[] bytes = await ReadAndCacheAsync(motorNoiseEntry, result, state, cancellationToken).ConfigureAwait(false);
            foreach (string rel in BveReferenceParser.ParseMotorNoiseConfig(BveEncodingDetector.Decode(bytes).Text))
            {
                TryAddRelative(motorNoiseEntry.VirtualPath, rel, "Vehicle.MotorNoiseTable", addFile, result);
            }
        }

        private async Task ProcessPluginXmlAsync(
            DriveIndexEntry xmlEntry,
            DependencyResolverOptions options,
            DependencyResolutionResult result,
            ResolveState state,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            HashSet<string> syncedPluginFolders,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(xmlEntry.VirtualPath)) return;
            addFile(xmlEntry);

            byte[] bytes = await ReadAndCacheAsync(xmlEntry, result, state, cancellationToken).ConfigureAwait(false);
            string xmlText = BveEncodingDetector.Decode(bytes).Text;
            foreach (string rel in BveReferenceParser.ParseBveExXmlPaths(xmlText, includeImages: false))
            {
                DriveIndexEntry target;
                if (!TryResolveEntry(xmlEntry.VirtualPath, rel, "BveEx.PluginXml", result, out target))
                {
                    continue;
                }
                string ext = BvePathNormalizer.GetExtension(target.VirtualPath);
                if (ext == ".dll")
                {
                    await ProcessPluginDllAsync(target, options, result, state, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
                }
                else if (ext == ".xml")
                {
                    await ProcessPluginXmlAsync(target, options, result, state, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    addFile(target);
                }
            }
        }

        private async Task ProcessPluginDllAsync(
            DriveIndexEntry dllEntry,
            DependencyResolverOptions options,
            DependencyResolutionResult result,
            ResolveState state,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            HashSet<string> syncedPluginFolders,
            CancellationToken cancellationToken)
        {
            addFile(dllEntry);

            string parentDir = BvePathNormalizer.GetDirectoryName(dllEntry.VirtualPath);
            string parentName = BvePathNormalizer.GetFileName(parentDir);

            // Check detailmodules*.txt beside the DLL so chained child DLLs are also traced.
            bool hasDetailModules = false;
            string[] detailFiles = { "detailmodules.txt", "detailmodulesx64.txt" };
            foreach (string detailName in detailFiles)
            {
                string detailPath = BvePathNormalizer.Combine(parentDir, detailName);
                DriveIndexEntry detailEntry;
                if (_index.TryGetByPath(detailPath, out detailEntry) && !detailEntry.IsFolder)
                {
                    hasDetailModules = true;
                    if (parsedFiles.Add(detailEntry.VirtualPath))
                    {
                        addFile(detailEntry);
                        byte[] bytes = await ReadAndCacheAsync(detailEntry, result, state, cancellationToken).ConfigureAwait(false);
                        foreach (string childRel in BveReferenceParser.ParseDetailModules(BveEncodingDetector.Decode(bytes).Text))
                        {
                            DriveIndexEntry childEntry;
                            if (TryResolveEntry(detailEntry.VirtualPath, childRel, "DetailModules", result, out childEntry))
                            {
                                await ProcessPluginDllAsync(childEntry, options, result, state, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
                            }
                        }
                    }
                }
            }

            // Guarded plugin parent-folder auto-sync:
            // Only recursively sync if inside a dedicated plugin subfolder AND within file-count/byte caps.
            if (string.IsNullOrEmpty(parentDir) || syncedPluginFolders.Contains(parentDir))
            {
                return;
            }

            string dllFileName = BvePathNormalizer.GetFileName(dllEntry.VirtualPath);
            if (IsDedicatedPluginFolder(parentDir, parentName, dllFileName, hasDetailModules, result.RouteFolderPath, state.VehicleFolders))
            {
                IList<DriveIndexEntry> subtree = _index.GetFilesUnderFolder(parentDir, recursive: true);
                long subtreeBytes = subtree.Sum(f => Math.Max(0L, f.Size));
                if (subtree.Count <= options.MaxAutoSyncFolderFiles && subtreeBytes <= options.MaxAutoSyncFolderBytes)
                {
                    syncedPluginFolders.Add(parentDir);
                    foreach (DriveIndexEntry f in subtree)
                    {
                        addFile(f);
                    }
                    return;
                }

                result.Warnings.Add(
                    $"Plugin folder '{parentDir}' exceeded auto-sync guard ({subtree.Count} files, {subtreeBytes} bytes). " +
                    "Only DLL and sidecar config files were added.");
            }

            // Conservative sidecar fallback (for DLLs sitting in root/vehicle/oversized folders)
            syncedPluginFolders.Add(parentDir);
            foreach (DriveIndexEntry sibling in _index.GetDirectChildren(parentDir))
            {
                if (!sibling.IsFolder && SidecarConfigExtensions.Contains(BvePathNormalizer.GetExtension(sibling.VirtualPath)))
                {
                    addFile(sibling);
                }
            }
        }

        private static bool IsDedicatedPluginFolder(
            string parentDir,
            string parentName,
            string dllFileName,
            bool hasDetailModules,
            string routeFolderPath,
            HashSet<string> vehicleFolders)
        {
            if (string.IsNullOrEmpty(parentDir))
            {
                return false;
            }
            if ((vehicleFolders != null && vehicleFolders.Contains(parentDir)) ||
                (!string.IsNullOrEmpty(routeFolderPath) && string.Equals(parentDir, routeFolderPath, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
            if (DedicatedPluginFolderNames.Contains(parentName) || hasDetailModules)
            {
                return true;
            }
            if (!string.IsNullOrEmpty(dllFileName) && dllFileName.StartsWith("detailmanager", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            string[] segments = parentDir.Split('\\');
            for (int i = 0; i < segments.Length; i++)
            {
                if (DedicatedPluginFolderNames.Contains(segments[i]))
                {
                    return true;
                }
            }
            return false;
        }

        private async Task ProcessRichLoadConventionAsync(
            DriveIndexEntry scenarioEntry,
            DependencyResolutionResult result,
            ResolveState state,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            CancellationToken cancellationToken)
        {
            string scenarioStem = BvePathNormalizer.GetFileNameWithoutExtension(scenarioEntry.VirtualPath);
            string searchDir = BvePathNormalizer.GetDirectoryName(scenarioEntry.VirtualPath);
            DriveIndexEntry xmlEntry = null;

            while (true)
            {
                string xmlPath = BvePathNormalizer.Combine(searchDir, "BveEx.RichLoad\\" + scenarioStem + ".xml");
                if (_index.TryGetByPath(xmlPath, out xmlEntry) && !xmlEntry.IsFolder)
                {
                    break;
                }
                xmlEntry = null;
                if (string.IsNullOrEmpty(searchDir))
                {
                    break;
                }
                searchDir = BvePathNormalizer.GetDirectoryName(searchDir);
            }

            if (xmlEntry == null || !parsedFiles.Add(xmlEntry.VirtualPath))
            {
                return;
            }

            addFile(xmlEntry);
            byte[] bytes = await ReadAndCacheAsync(xmlEntry, result, state, cancellationToken).ConfigureAwait(false);
            foreach (string rel in BveReferenceParser.ParseBveExXmlPaths(BveEncodingDetector.Decode(bytes).Text, includeImages: true))
            {
                TryAddRelative(xmlEntry.VirtualPath, rel, "BveEx.RichLoad", addFile, result);
            }
        }

        private async Task PrefetchBatchAsync(
            IList<DriveIndexEntry> entries,
            DependencyResolutionResult result,
            ResolveState state,
            CancellationToken cancellationToken)
        {
            if (entries == null || entries.Count == 0)
            {
                return;
            }

            // Group uncached entries by EffectiveFileId so shortcuts pointing to the same file only fetch once.
            var groups = new Dictionary<string, List<DriveIndexEntry>>(StringComparer.OrdinalIgnoreCase);
            var uniqueTargets = new List<Tuple<DriveIndexEntry, List<DriveIndexEntry>>>();
            for (int i = 0; i < entries.Count; i++)
            {
                DriveIndexEntry entry = entries[i];
                if (entry == null || entry.IsFolder) continue;
                lock (state.Sync)
                {
                    if (result.PrefetchedTextBytes.ContainsKey(entry.VirtualPath))
                    {
                        continue;
                    }
                }
                DriveIndexEntry target = _index.ResolveShortcut(entry) ?? entry;
                string key = target.EffectiveFileId;
                List<DriveIndexEntry> aliases;
                if (!groups.TryGetValue(key, out aliases))
                {
                    aliases = new List<DriveIndexEntry>();
                    groups[key] = aliases;
                    uniqueTargets.Add(Tuple.Create(target, aliases));
                }
                aliases.Add(entry);
            }

            if (uniqueTargets.Count == 0)
            {
                return;
            }

            Interlocked.Add(ref state.DiscoveredReads, uniqueTargets.Count);

            if (uniqueTargets.Count == 1)
            {
                byte[] singleBytes = await ReadAndCacheAsync(uniqueTargets[0].Item2[0], result, state, cancellationToken).ConfigureAwait(false);
                for (int j = 1; j < uniqueTargets[0].Item2.Count; j++)
                {
                    StorePrefetchIfWithinBudget(uniqueTargets[0].Item2[j].VirtualPath, singleBytes, result, state);
                }
                return;
            }

            using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (var gate = new SemaphoreSlim(state.MaxConcurrency, state.MaxConcurrency))
            {
                var tasks = new List<Task>(uniqueTargets.Count);
                Exception fatal = null;
                try
                {
                    for (int i = 0; i < uniqueTargets.Count; i++)
                    {
                        Tuple<DriveIndexEntry, List<DriveIndexEntry>> item = uniqueTargets[i];
                        await gate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                        tasks.Add(Task.Run(async () =>
                        {
                            try
                            {
                                byte[] bytes = await _reader.ReadBytesAsync(item.Item1, linkedCts.Token).ConfigureAwait(false);
                                byte[] safeBytes = bytes ?? new byte[0];
                                for (int j = 0; j < item.Item2.Count; j++)
                                {
                                    StorePrefetchIfWithinBudget(item.Item2[j].VirtualPath, safeBytes, result, state);
                                }
                                ReportReadProgress(state, item.Item2[0].VirtualPath);
                            }
                            catch (OperationCanceledException)
                            {
                                // Handled via outer token.
                            }
                            catch (Exception ex)
                            {
                                Interlocked.CompareExchange(ref fatal, ex, null);
                                linkedCts.Cancel();
                            }
                            finally
                            {
                                gate.Release();
                            }
                        }));
                    }
                }
                catch (OperationCanceledException)
                {
                    // Wait for already-dispatched workers before disposing SemaphoreSlim.
                }
                finally
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (fatal != null)
                {
                    throw fatal;
                }
            }
        }

        private async Task ProcessModelsParallelAsync(
            IList<DriveIndexEntry> models,
            DependencyResolutionResult result,
            ResolveState state,
            Action<DriveIndexEntry> addFile,
            CancellationToken cancellationToken)
        {
            var uniqueTargets = new List<Tuple<DriveIndexEntry, List<DriveIndexEntry>>>();
            var byEffectiveId = new Dictionary<string, List<DriveIndexEntry>>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < models.Count; i++)
            {
                DriveIndexEntry model = models[i];
                DriveIndexEntry target = _index.ResolveShortcut(model) ?? model;
                string key = target.EffectiveFileId;
                List<DriveIndexEntry> aliases;
                if (!byEffectiveId.TryGetValue(key, out aliases))
                {
                    aliases = new List<DriveIndexEntry>();
                    byEffectiveId[key] = aliases;
                    uniqueTargets.Add(Tuple.Create(target, aliases));
                }
                aliases.Add(model);
            }

            if (uniqueTargets.Count == 0)
            {
                return;
            }

            Interlocked.Add(ref state.DiscoveredReads, uniqueTargets.Count);
            var outcomes = new ModelParseOutcome[uniqueTargets.Count];

            using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            using (var gate = new SemaphoreSlim(state.MaxConcurrency, state.MaxConcurrency))
            {
                var tasks = new List<Task>(uniqueTargets.Count);
                Exception fatal = null;
                try
                {
                    for (int i = 0; i < uniqueTargets.Count; i++)
                    {
                        int idx = i;
                        Tuple<DriveIndexEntry, List<DriveIndexEntry>> item = uniqueTargets[idx];
                        await gate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                        tasks.Add(Task.Run(async () =>
                        {
                            DriveIndexEntry primaryEntry = item.Item2[0];
                            try
                            {
                                byte[] bytes = null;
                                lock (state.Sync)
                                {
                                    result.PrefetchedTextBytes.TryGetValue(primaryEntry.VirtualPath, out bytes);
                                }
                                if (bytes == null)
                                {
                                    bytes = await _reader.ReadBytesAsync(item.Item1, linkedCts.Token).ConfigureAwait(false) ?? new byte[0];
                                    for (int j = 0; j < item.Item2.Count; j++)
                                    {
                                        StorePrefetchIfWithinBudget(item.Item2[j].VirtualPath, bytes, result, state);
                                    }
                                }

                                string ext = BvePathNormalizer.GetExtension(primaryEntry.VirtualPath);
                                var outcome = new ModelParseOutcome { Entry = primaryEntry };
                                if (ext == ".x")
                                {
                                    ParsedXModelResult xRes = BveReferenceParser.ParseXModel(bytes);
                                    outcome.IsBinary = xRes.IsBinary;
                                    outcome.IsCompressed = xRes.IsCompressed;
                                    outcome.Textures.AddRange(xRes.TexturePaths);
                                }
                                else
                                {
                                    IList<string> textures = BveReferenceParser.ParseCsvOrB3dModel(BveEncodingDetector.Decode(bytes).Text);
                                    outcome.Textures.AddRange(textures);
                                }
                                outcomes[idx] = outcome;
                                ReportReadProgress(state, primaryEntry.VirtualPath);
                            }
                            catch (OperationCanceledException)
                            {
                                // Handled via outer token.
                            }
                            catch (Drive.OAuthReauthRequiredException ex)
                            {
                                Interlocked.CompareExchange(ref fatal, ex, null);
                                linkedCts.Cancel();
                            }
                            catch (Drive.DriveQuotaExceededException ex)
                            {
                                Interlocked.CompareExchange(ref fatal, ex, null);
                                linkedCts.Cancel();
                            }
                            catch (Drive.AbusiveFileBlockedException ex)
                            {
                                Interlocked.CompareExchange(ref fatal, ex, null);
                                linkedCts.Cancel();
                            }
                            catch (Exception ex)
                            {
                                outcomes[idx] = new ModelParseOutcome { Entry = primaryEntry, Failed = true, ErrorMessage = ex.Message };
                                ReportReadProgress(state, primaryEntry.VirtualPath);
                            }
                            finally
                            {
                                gate.Release();
                            }
                        }));
                    }
                }
                catch (OperationCanceledException)
                {
                    // Wait for already-dispatched workers before disposing SemaphoreSlim.
                }
                finally
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }

                cancellationToken.ThrowIfCancellationRequested();
                if (fatal != null)
                {
                    throw fatal;
                }
            }

            for (int i = 0; i < outcomes.Length; i++)
            {
                ModelParseOutcome outcome = outcomes[i];
                if (outcome == null) continue;
                List<DriveIndexEntry> aliases = uniqueTargets[i].Item2;
                if (outcome.Failed)
                {
                    result.Warnings.Add($"Failed to inspect model '{outcome.Entry.VirtualPath}' (will still try downloading): {outcome.ErrorMessage}");
                    continue;
                }

                for (int j = 0; j < aliases.Count; j++)
                {
                    DriveIndexEntry modelEntry = aliases[j];
                    string kind = BvePathNormalizer.GetExtension(modelEntry.VirtualPath) == ".x" ? "Model.X.Texture" : "Model.Texture";
                    foreach (string tex in outcome.Textures)
                    {
                        TryAddRelative(modelEntry.VirtualPath, tex, kind, addFile, result);
                    }
                    if (outcome.IsCompressed)
                    {
                        result.Warnings.Add($"Compressed .x model (bzip/tzip) cannot be scanned for textures (consider whole route sync if textures are missing): {modelEntry.VirtualPath}");
                    }
                    else if (outcome.IsBinary && outcome.Textures.Count == 0)
                    {
                        result.Warnings.Add($"Binary .x model had no extractable texture names (consider whole route sync if textures are missing): {modelEntry.VirtualPath}");
                    }
                }
            }
        }

        private void AddFolderRecursively(string folderPath, Action<DriveIndexEntry> addFile, DependencyResolutionResult result, string reason)
        {
            string norm = BvePathNormalizer.NormalizeRelativePath(folderPath);
            if (string.IsNullOrEmpty(norm))
            {
                result.Warnings.Add($"Skipped empty or unsafe folder rule ({reason}): {folderPath}");
                return;
            }
            IList<DriveIndexEntry> files = _index.GetFilesUnderFolder(norm, recursive: true);
            foreach (DriveIndexEntry f in files)
            {
                addFile(f);
            }
        }

        private bool TryAddRelative(
            string sourceFile,
            string rawRef,
            string kind,
            Action<DriveIndexEntry> addFile,
            DependencyResolutionResult result)
        {
            DriveIndexEntry entry;
            if (TryResolveEntry(sourceFile, rawRef, kind, result, out entry))
            {
                addFile(entry);
                return true;
            }
            return false;
        }

        private bool TryResolveMapExisting(string rootMapPath, string currentMapPath, string rawRef, out DriveIndexEntry entry)
        {
            // BVE5/6 expands `include` textually into the root map file, so paths inside included maps
            // resolve relative to rootMapPath first.
            if (TryResolveExisting(rootMapPath, rawRef, out entry))
            {
                return true;
            }
            if (!string.Equals(rootMapPath, currentMapPath, StringComparison.OrdinalIgnoreCase))
            {
                return TryResolveExisting(currentMapPath, rawRef, out entry);
            }
            return false;
        }

        private bool TryResolveMapEntry(
            string rootMapPath,
            string currentMapPath,
            string rawRef,
            string kind,
            DependencyResolutionResult result,
            out DriveIndexEntry entry)
        {
            if (TryResolveExisting(rootMapPath, rawRef, out entry))
            {
                return true;
            }
            if (!string.Equals(rootMapPath, currentMapPath, StringComparison.OrdinalIgnoreCase) &&
                TryResolveExisting(currentMapPath, rawRef, out entry))
            {
                result.Warnings.Add(
                    $"Resolved '{rawRef}' [{kind}] relative to included map '{currentMapPath}' because it was not found relative to root map '{rootMapPath}'.");
                return true;
            }

            string resolvedPath;
            string reason;
            if (!BvePathNormalizer.TryResolveRelative(rootMapPath, rawRef, out resolvedPath))
            {
                reason = $"Unsafe or absolute path in {kind}.";
            }
            else
            {
                reason = $"Not found in Drive index ({resolvedPath}) [{kind}].";
            }
            entry = null;
            result.UnresolvedReferences.Add(new UnresolvedReferenceInfo
            {
                SourceFile = currentMapPath,
                RawReference = rawRef,
                Reason = reason
            });
            return false;
        }

        private bool TryResolveExisting(string sourceFile, string rawRef, out DriveIndexEntry entry)
        {
            entry = null;
            string resolvedPath;
            if (!BvePathNormalizer.TryResolveRelative(sourceFile, rawRef, out resolvedPath))
            {
                return false;
            }
            if (!_index.TryGetByPath(resolvedPath, out entry) || entry.IsFolder)
            {
                entry = null;
                return false;
            }
            return true;
        }

        private bool TryResolveEntry(
            string sourceFile,
            string rawRef,
            string kind,
            DependencyResolutionResult result,
            out DriveIndexEntry entry)
        {
            entry = null;
            string resolvedPath;
            if (!BvePathNormalizer.TryResolveRelative(sourceFile, rawRef, out resolvedPath))
            {
                result.UnresolvedReferences.Add(new UnresolvedReferenceInfo
                {
                    SourceFile = sourceFile,
                    RawReference = rawRef,
                    Reason = $"Unsafe or absolute path in {kind}."
                });
                return false;
            }

            if (!_index.TryGetByPath(resolvedPath, out entry) || entry.IsFolder)
            {
                entry = null;
                result.UnresolvedReferences.Add(new UnresolvedReferenceInfo
                {
                    SourceFile = sourceFile,
                    RawReference = rawRef,
                    Reason = $"Not found in Drive index ({resolvedPath}) [{kind}]."
                });
                return false;
            }

            return true;
        }

        private async Task<byte[]> ReadAndCacheAsync(
            DriveIndexEntry entry,
            DependencyResolutionResult result,
            ResolveState state,
            CancellationToken cancellationToken)
        {
            lock (state.Sync)
            {
                byte[] cached;
                if (result.PrefetchedTextBytes.TryGetValue(entry.VirtualPath, out cached))
                {
                    return cached;
                }
            }
            DriveIndexEntry target = _index.ResolveShortcut(entry) ?? entry;
            byte[] bytes = await _reader.ReadBytesAsync(target, cancellationToken).ConfigureAwait(false) ?? new byte[0];
            StorePrefetchIfWithinBudget(entry.VirtualPath, bytes, result, state);
            ReportReadProgress(state, entry.VirtualPath);
            return bytes;
        }

        private static void StorePrefetchIfWithinBudget(string virtualPath, byte[] bytes, DependencyResolutionResult result, ResolveState state)
        {
            if (bytes == null || bytes.Length > state.Options.MaxSinglePrefetchBytes)
            {
                return;
            }
            lock (state.Sync)
            {
                if (result.PrefetchedTextBytes.ContainsKey(virtualPath))
                {
                    return;
                }
                if (state.TotalCachedBytes + bytes.Length <= state.Options.MaxPrefetchCacheBytes)
                {
                    result.PrefetchedTextBytes[virtualPath] = bytes;
                    state.TotalCachedBytes += bytes.Length;
                }
            }
        }

        private static void ReportReadProgress(ResolveState state, string currentFile)
        {
            int done = Interlocked.Increment(ref state.CompletedReads);
            int total = Volatile.Read(ref state.DiscoveredReads);
            if (state.Progress == null)
            {
                return;
            }
            if (done == 1 || done >= total || total < 100 || done % 4 == 0)
            {
                state.Progress.Report(new DependencyResolveProgress
                {
                    CompletedReads = done,
                    DiscoveredReads = Math.Max(done, total),
                    PlannedFiles = Volatile.Read(ref state.PlannedCountSnapshot),
                    CurrentFile = currentFile ?? string.Empty
                });
            }
        }

        private static DriveIndexEntry CreateEffectiveCopy(DriveIndexEntry linkEntry, DriveIndexEntry resolvedTarget)
        {
            return new DriveIndexEntry
            {
                FileId = resolvedTarget.EffectiveFileId,
                Name = linkEntry.Name,
                ParentId = linkEntry.ParentId,
                VirtualPath = linkEntry.VirtualPath,
                MimeType = resolvedTarget.MimeType,
                Size = resolvedTarget.Size > 0 ? resolvedTarget.Size : linkEntry.Size,
                ModifiedTimeUtc = !string.IsNullOrEmpty(resolvedTarget.ModifiedTimeUtc) ? resolvedTarget.ModifiedTimeUtc : linkEntry.ModifiedTimeUtc,
                Md5Checksum = !string.IsNullOrEmpty(resolvedTarget.Md5Checksum) ? resolvedTarget.Md5Checksum : linkEntry.Md5Checksum,
                ResourceKey = !string.IsNullOrEmpty(resolvedTarget.ResourceKey) ? resolvedTarget.ResourceKey : linkEntry.ResourceKey
            };
        }
    }
}
