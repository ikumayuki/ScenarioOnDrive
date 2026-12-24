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

    public sealed class DependencyResolverOptions
    {
        public bool Is64BitTarget { get; set; } = true;
        public bool DownloadBothPluginArchitectures { get; set; } = false;
        public int MaxAutoSyncFolderFiles { get; set; } = 500;
        public long MaxAutoSyncFolderBytes { get; set; } = 256L * 1024 * 1024;
        public bool ForceWholeVehicleFolders { get; set; } = false;
        public bool ForceWholeRouteFolder { get; set; } = false;
        public int MaxParseDepth { get; set; } = 32;
    }

    /// <summary>
    /// Walks the BVE5/6 dependency graph starting from a Scenario entry in DriveIndex,
    /// fetching only text/XML/model header files needed to build the exact download manifest.
    /// Applies plugin folder guards, RichLoad conventions, and persisted learned rules.
    /// </summary>
    public sealed class DependencyResolver
    {
        private static readonly HashSet<string> DedicatedPluginFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ats", "ats32", "ats64", "plugin", "plugins", "bveexplugins", "atsexplugins",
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

        public async Task<DependencyResolutionResult> ResolveAsync(
            DriveIndexEntry scenarioEntry,
            DependencyResolverOptions options,
            CancellationToken cancellationToken = default(CancellationToken))
        {
            if (scenarioEntry == null) throw new ArgumentNullException(nameof(scenarioEntry));
            options = options ?? new DependencyResolverOptions();

            var result = new DependencyResolutionResult
            {
                ScenarioEntry = scenarioEntry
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
                }
            };

            addFile(scenarioEntry);

            byte[] scenarioBytes = await ReadAndCacheAsync(scenarioEntry, result, cancellationToken).ConfigureAwait(false);
            ParsedScenarioFile scenario = BveReferenceParser.ParseScenario(BveEncodingDetector.Decode(scenarioBytes).Text);
            result.ScenarioTitle = !string.IsNullOrWhiteSpace(scenario.Title)
                ? scenario.Title
                : BvePathNormalizer.GetFileNameWithoutExtension(scenarioEntry.VirtualPath);

            // Scenario image
            foreach (string img in scenario.Images)
            {
                TryAddRelative(scenarioEntry.VirtualPath, img, "Scenario.Image", addFile, result);
            }

            // Route maps
            foreach (string routeRel in scenario.Routes)
            {
                DriveIndexEntry mapEntry;
                if (TryResolveEntry(scenarioEntry.VirtualPath, routeRel, "Scenario.Route", result, out mapEntry))
                {
                    if (string.IsNullOrEmpty(result.RouteFolderPath))
                    {
                        result.RouteFolderPath = BvePathNormalizer.GetDirectoryName(mapEntry.VirtualPath);
                    }
                    await ProcessMapAsync(mapEntry, 0, options, result, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
                }
            }

            // Vehicles
            foreach (string vehRel in scenario.Vehicles)
            {
                DriveIndexEntry vehEntry;
                if (TryResolveEntry(scenarioEntry.VirtualPath, vehRel, "Scenario.Vehicle", result, out vehEntry))
                {
                    string vehDir = BvePathNormalizer.GetDirectoryName(vehEntry.VirtualPath);
                    if (!string.IsNullOrEmpty(vehDir))
                    {
                        vehicleFolders.Add(vehDir);
                    }
                    await ProcessVehicleAsync(vehEntry, options, result, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
                }
            }

            result.VehicleFolderPaths = vehicleFolders.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

            // RichLoad convention: Scenarios\BveEx.RichLoad\<ScenarioNameWithoutExt>.xml
            await ProcessRichLoadConventionAsync(scenarioEntry, result, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);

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
            int depth,
            DependencyResolverOptions options,
            DependencyResolutionResult result,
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

            byte[] bytes = await ReadAndCacheAsync(mapEntry, result, cancellationToken).ConfigureAwait(false);
            string text = BveEncodingDetector.Decode(bytes).Text;
            IList<ParsedReference> refs = BveReferenceParser.ParseMap(text);

            foreach (ParsedReference r in refs)
            {
                if (r.IsDynamic)
                {
                    result.UnresolvedReferences.Add(new UnresolvedReferenceInfo
                    {
                        SourceFile = mapEntry.VirtualPath,
                        RawReference = r.RawPath,
                        Reason = $"Dynamic expression in {r.Kind} could not be statically resolved."
                    });
                    continue;
                }

                DriveIndexEntry target;
                if (!TryResolveEntry(mapEntry.VirtualPath, r.RawPath, r.Kind, result, out target))
                {
                    continue;
                }

                string kindLower = r.Kind.ToLowerInvariant();
                if (kindLower == "include")
                {
                    await ProcessMapAsync(target, depth + 1, options, result, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
                }
                else if (kindLower == "structure.load")
                {
                    await ProcessStructureListAsync(target, options, result, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);
                }
                else if (kindLower == "sound.load" || kindLower == "sound3d.load")
                {
                    await ProcessSoundListAsync(target, result, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);
                }
                else if (kindLower == "train.add" || kindLower == "train.load")
                {
                    await ProcessOtherTrainAsync(target, options, result, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);
                }
                else if (kindLower.EndsWith("mapplugin.load"))
                {
                    await ProcessPluginXmlAsync(target, options, result, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
                }
                else if (kindLower.EndsWith("mapplugin.loadassembly"))
                {
                    await ProcessPluginDllAsync(target, options, result, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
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
            DependencyResolverOptions options,
            DependencyResolutionResult result,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(listEntry.VirtualPath)) return;
            addFile(listEntry);

            byte[] bytes = await ReadAndCacheAsync(listEntry, result, cancellationToken).ConfigureAwait(false);
            IList<string> modelPaths = BveReferenceParser.ParseKeyPathList(BveEncodingDetector.Decode(bytes).Text);

            foreach (string rel in modelPaths)
            {
                DriveIndexEntry modelEntry;
                if (!TryResolveEntry(listEntry.VirtualPath, rel, "StructureList", result, out modelEntry))
                {
                    continue;
                }
                await ProcessModelFileAsync(modelEntry, options, result, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task ProcessModelFileAsync(
            DriveIndexEntry modelEntry,
            DependencyResolverOptions options,
            DependencyResolutionResult result,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(modelEntry.VirtualPath)) return;
            addFile(modelEntry);

            string ext = BvePathNormalizer.GetExtension(modelEntry.VirtualPath);
            if (ext == ".x")
            {
                byte[] bytes = await ReadAndCacheAsync(modelEntry, result, cancellationToken).ConfigureAwait(false);
                ParsedXModelResult xResult = BveReferenceParser.ParseXModel(bytes);
                foreach (string tex in xResult.TexturePaths)
                {
                    TryAddRelative(modelEntry.VirtualPath, tex, "Model.X.Texture", addFile, result);
                }
                if (xResult.IsBinary && xResult.TexturePaths.Count == 0)
                {
                    result.Warnings.Add($"Binary .x model had no extractable texture names (consider whole route sync if textures are missing): {modelEntry.VirtualPath}");
                }
            }
            else if (ext == ".csv" || ext == ".b3d")
            {
                byte[] bytes = await ReadAndCacheAsync(modelEntry, result, cancellationToken).ConfigureAwait(false);
                IList<string> textures = BveReferenceParser.ParseCsvOrB3dModel(BveEncodingDetector.Decode(bytes).Text);
                foreach (string tex in textures)
                {
                    TryAddRelative(modelEntry.VirtualPath, tex, "Model.Texture", addFile, result);
                }
            }
        }

        private async Task ProcessSoundListAsync(
            DriveIndexEntry listEntry,
            DependencyResolutionResult result,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(listEntry.VirtualPath)) return;
            addFile(listEntry);

            byte[] bytes = await ReadAndCacheAsync(listEntry, result, cancellationToken).ConfigureAwait(false);
            foreach (string rel in BveReferenceParser.ParseKeyPathList(BveEncodingDetector.Decode(bytes).Text))
            {
                TryAddRelative(listEntry.VirtualPath, rel, "SoundList", addFile, result);
            }
        }

        private async Task ProcessOtherTrainAsync(
            DriveIndexEntry trainEntry,
            DependencyResolverOptions options,
            DependencyResolutionResult result,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(trainEntry.VirtualPath)) return;
            addFile(trainEntry);

            string ext = BvePathNormalizer.GetExtension(trainEntry.VirtualPath);
            if (ext == ".txt" || ext == ".csv")
            {
                byte[] bytes = await ReadAndCacheAsync(trainEntry, result, cancellationToken).ConfigureAwait(false);
                string text = BveEncodingDetector.Decode(bytes).Text;
                if (text.TrimStart().StartsWith("BveTs Train", StringComparison.OrdinalIgnoreCase))
                {
                    // BveTs Train files reference Structure/Sound3D keys already loaded by Map.txt.
                    return;
                }
                foreach (string lineRef in BveReferenceParser.ParseKeyPathList(text))
                {
                    string refExt = BvePathNormalizer.GetExtension(lineRef);
                    if (refExt == ".x" || refExt == ".csv" || refExt == ".b3d")
                    {
                        DriveIndexEntry modelEntry;
                        if (TryResolveEntry(trainEntry.VirtualPath, lineRef, "Train.Model", result, out modelEntry))
                        {
                            await ProcessModelFileAsync(modelEntry, options, result, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    else if (!string.IsNullOrEmpty(refExt))
                    {
                        TryAddRelative(trainEntry.VirtualPath, lineRef, "Train.Asset", addFile, result);
                    }
                }
            }
        }

        private async Task ProcessVehicleAsync(
            DriveIndexEntry vehEntry,
            DependencyResolverOptions options,
            DependencyResolutionResult result,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            HashSet<string> syncedPluginFolders,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(vehEntry.VirtualPath)) return;
            addFile(vehEntry);

            byte[] bytes = await ReadAndCacheAsync(vehEntry, result, cancellationToken).ConfigureAwait(false);
            ParsedVehicleFile veh = BveReferenceParser.ParseVehicle(BveEncodingDetector.Decode(bytes).Text);

            foreach (string rel in veh.PerformanceCurves)
                TryAddRelative(vehEntry.VirtualPath, rel, "Vehicle.PerformanceCurve", addFile, result);
            foreach (string rel in veh.Parameters)
                TryAddRelative(vehEntry.VirtualPath, rel, "Vehicle.Parameters", addFile, result);

            foreach (string rel in veh.Panels)
            {
                DriveIndexEntry panelEntry;
                if (TryResolveEntry(vehEntry.VirtualPath, rel, "Vehicle.Panel", result, out panelEntry))
                {
                    await ProcessPanelAsync(panelEntry, result, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);
                }
            }

            foreach (string rel in veh.Sounds)
            {
                DriveIndexEntry soundEntry;
                if (TryResolveEntry(vehEntry.VirtualPath, rel, "Vehicle.Sound", result, out soundEntry))
                {
                    await ProcessVehicleSoundAsync(soundEntry, result, addFile, parsedFiles, cancellationToken).ConfigureAwait(false);
                }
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
                    await ProcessPluginDllAsync(dllEntry, options, result, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
                }
            }

            // Convention: BveEX VehiclePluginUsing.xml next to Vehicle.txt or in BveExPlugins/AtsExPlugins
            string vehDir = BvePathNormalizer.GetDirectoryName(vehEntry.VirtualPath);
            string[] xmlCandidates =
            {
                BvePathNormalizer.Combine(vehDir, "VehiclePluginUsing.xml"),
                BvePathNormalizer.Combine(vehDir, "BveExPlugins\\VehiclePluginUsing.xml"),
                BvePathNormalizer.Combine(vehDir, "AtsExPlugins\\VehiclePluginUsing.xml")
            };
            foreach (string candidate in xmlCandidates)
            {
                DriveIndexEntry xmlEntry;
                if (_index.TryGetByPath(candidate, out xmlEntry) && !xmlEntry.IsFolder)
                {
                    await ProcessPluginXmlAsync(xmlEntry, options, result, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private async Task ProcessPanelAsync(
            DriveIndexEntry panelEntry,
            DependencyResolutionResult result,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(panelEntry.VirtualPath)) return;
            addFile(panelEntry);

            byte[] bytes = await ReadAndCacheAsync(panelEntry, result, cancellationToken).ConfigureAwait(false);
            foreach (string rel in BveReferenceParser.ParsePanelConfig(BveEncodingDetector.Decode(bytes).Text))
            {
                TryAddRelative(panelEntry.VirtualPath, rel, "Panel.Image", addFile, result);
            }
        }

        private async Task ProcessVehicleSoundAsync(
            DriveIndexEntry soundEntry,
            DependencyResolutionResult result,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(soundEntry.VirtualPath)) return;
            addFile(soundEntry);

            byte[] bytes = await ReadAndCacheAsync(soundEntry, result, cancellationToken).ConfigureAwait(false);
            foreach (string rel in BveReferenceParser.ParseVehicleSoundConfig(BveEncodingDetector.Decode(bytes).Text))
            {
                TryAddRelative(soundEntry.VirtualPath, rel, "Vehicle.SoundAsset", addFile, result);
            }
        }

        private async Task ProcessPluginXmlAsync(
            DriveIndexEntry xmlEntry,
            DependencyResolverOptions options,
            DependencyResolutionResult result,
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            HashSet<string> syncedPluginFolders,
            CancellationToken cancellationToken)
        {
            if (!parsedFiles.Add(xmlEntry.VirtualPath)) return;
            addFile(xmlEntry);

            byte[] bytes = await ReadAndCacheAsync(xmlEntry, result, cancellationToken).ConfigureAwait(false);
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
                    await ProcessPluginDllAsync(target, options, result, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
                }
                else if (ext == ".xml")
                {
                    await ProcessPluginXmlAsync(target, options, result, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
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
            Action<DriveIndexEntry> addFile,
            HashSet<string> parsedFiles,
            HashSet<string> syncedPluginFolders,
            CancellationToken cancellationToken)
        {
            addFile(dllEntry);

            string parentDir = BvePathNormalizer.GetDirectoryName(dllEntry.VirtualPath);
            string parentName = BvePathNormalizer.GetFileName(parentDir);

            // Check detailmodules*.txt beside the DLL so chained child DLLs are also traced.
            string[] detailFiles = { "detailmodules.txt", "detailmodulesx64.txt" };
            foreach (string detailName in detailFiles)
            {
                string detailPath = BvePathNormalizer.Combine(parentDir, detailName);
                DriveIndexEntry detailEntry;
                if (_index.TryGetByPath(detailPath, out detailEntry) && !detailEntry.IsFolder && parsedFiles.Add(detailEntry.VirtualPath))
                {
                    addFile(detailEntry);
                    byte[] bytes = await ReadAndCacheAsync(detailEntry, result, cancellationToken).ConfigureAwait(false);
                    foreach (string childRel in BveReferenceParser.ParseDetailModules(BveEncodingDetector.Decode(bytes).Text))
                    {
                        DriveIndexEntry childEntry;
                        if (TryResolveEntry(detailEntry.VirtualPath, childRel, "DetailModules", result, out childEntry))
                        {
                            await ProcessPluginDllAsync(childEntry, options, result, addFile, parsedFiles, syncedPluginFolders, cancellationToken).ConfigureAwait(false);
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

            if (DedicatedPluginFolderNames.Contains(parentName))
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

        private async Task ProcessRichLoadConventionAsync(
            DriveIndexEntry scenarioEntry,
            DependencyResolutionResult result,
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
            byte[] bytes = await ReadAndCacheAsync(xmlEntry, result, cancellationToken).ConfigureAwait(false);
            foreach (string rel in BveReferenceParser.ParseBveExXmlPaths(BveEncodingDetector.Decode(bytes).Text, includeImages: true))
            {
                TryAddRelative(xmlEntry.VirtualPath, rel, "BveEx.RichLoad", addFile, result);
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
            CancellationToken cancellationToken)
        {
            byte[] cached;
            if (result.PrefetchedTextBytes.TryGetValue(entry.VirtualPath, out cached))
            {
                return cached;
            }
            DriveIndexEntry target = _index.ResolveShortcut(entry) ?? entry;
            byte[] bytes = await _reader.ReadBytesAsync(target, cancellationToken).ConfigureAwait(false);
            result.PrefetchedTextBytes[entry.VirtualPath] = bytes ?? new byte[0];
            return result.PrefetchedTextBytes[entry.VirtualPath];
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
