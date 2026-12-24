using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;

namespace ScenarioOnDrive.Core.Storage
{
    public enum SyncRuleScope
    {
        Scenario = 0,
        VehicleFolder = 1,
        RouteFolder = 2
    }

    [DataContract]
    public sealed class SyncOverrideRule
    {
        [DataMember(Name = "id")]
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        [DataMember(Name = "scope")]
        public SyncRuleScope Scope { get; set; }

        [DataMember(Name = "targetKey")]
        public string TargetKey { get; set; } = string.Empty;

        [DataMember(Name = "syncWholeTargetFolder")]
        public bool SyncWholeTargetFolder { get; set; }

        [DataMember(Name = "extraFolders")]
        public List<string> ExtraFolders { get; set; } = new List<string>();

        [DataMember(Name = "extraFiles")]
        public List<string> ExtraFiles { get; set; } = new List<string>();

        [DataMember(Name = "note")]
        public string Note { get; set; } = string.Empty;

        [DataMember(Name = "updatedUtc")]
        public string UpdatedUtc { get; set; } = DateTimeOffset.UtcNow.ToString("o");
    }

    [DataContract]
    public sealed class RuleDatabase
    {
        [DataMember(Name = "rules")]
        public List<SyncOverrideRule> Rules { get; set; } = new List<SyncOverrideRule>();
    }

    /// <summary>
    /// Persists tiny learned sync rules across sessions so deleting real-file caches
    /// after every play never forces users to rediscover missing plugin files.
    /// </summary>
    public sealed class RuleStore
    {
        private readonly string _filePath;
        private RuleDatabase _db;

        public RuleStore(string filePath)
        {
            _filePath = filePath;
            _db = JsonFileStore.LoadOrDefault(filePath, () => new RuleDatabase());
            if (_db.Rules == null)
            {
                _db.Rules = new List<SyncOverrideRule>();
            }
        }

        public IReadOnlyList<SyncOverrideRule> Rules => _db.Rules;

        public void Save()
        {
            JsonFileStore.SaveAtomic(_filePath, _db);
        }

        public SyncOverrideRule UpsertWholeFolderRule(SyncRuleScope scope, string targetKey, string note)
        {
            string normalizedKey = NormalizeKey(targetKey);
            SyncOverrideRule existing = _db.Rules.FirstOrDefault(r =>
                r.Scope == scope && string.Equals(NormalizeKey(r.TargetKey), normalizedKey, StringComparison.OrdinalIgnoreCase));

            if (existing == null)
            {
                existing = new SyncOverrideRule
                {
                    Scope = scope,
                    TargetKey = normalizedKey,
                    SyncWholeTargetFolder = true,
                    Note = note ?? string.Empty,
                    UpdatedUtc = DateTimeOffset.UtcNow.ToString("o")
                };
                _db.Rules.Add(existing);
            }
            else
            {
                existing.SyncWholeTargetFolder = true;
                if (!string.IsNullOrEmpty(note))
                {
                    existing.Note = note;
                }
                existing.UpdatedUtc = DateTimeOffset.UtcNow.ToString("o");
            }

            Save();
            return existing;
        }

        public SyncOverrideRule AddExtraPath(SyncRuleScope scope, string targetKey, string extraPath, bool isFolder, string note = null)
        {
            string normalizedKey = NormalizeKey(targetKey);
            string normalizedExtra = NormalizeKey(extraPath);
            SyncOverrideRule rule = _db.Rules.FirstOrDefault(r =>
                r.Scope == scope && string.Equals(NormalizeKey(r.TargetKey), normalizedKey, StringComparison.OrdinalIgnoreCase));

            if (rule == null)
            {
                rule = new SyncOverrideRule
                {
                    Scope = scope,
                    TargetKey = normalizedKey,
                    Note = note ?? string.Empty
                };
                _db.Rules.Add(rule);
            }

            List<string> list = isFolder ? rule.ExtraFolders : rule.ExtraFiles;
            if (list == null)
            {
                list = new List<string>();
                if (isFolder) rule.ExtraFolders = list; else rule.ExtraFiles = list;
            }
            if (!list.Any(p => string.Equals(NormalizeKey(p), normalizedExtra, StringComparison.OrdinalIgnoreCase)))
            {
                list.Add(normalizedExtra);
            }

            rule.UpdatedUtc = DateTimeOffset.UtcNow.ToString("o");
            Save();
            return rule;
        }

        public bool RemoveRule(string ruleId)
        {
            int removed = _db.Rules.RemoveAll(r => string.Equals(r.Id, ruleId, StringComparison.Ordinal));
            if (removed > 0)
            {
                Save();
                return true;
            }
            return false;
        }

        public IList<SyncOverrideRule> GetMatchingRules(string scenarioVirtualPath, IEnumerable<string> vehicleFolders, string routeFolder)
        {
            var matched = new List<SyncOverrideRule>();
            string normScenario = NormalizeKey(scenarioVirtualPath);
            string normRoute = NormalizeKey(routeFolder);
            var normVehicles = new HashSet<string>(
                (vehicleFolders ?? Enumerable.Empty<string>()).Select(NormalizeKey),
                StringComparer.OrdinalIgnoreCase);

            foreach (SyncOverrideRule rule in _db.Rules)
            {
                string key = NormalizeKey(rule.TargetKey);
                if (rule.Scope == SyncRuleScope.Scenario && string.Equals(key, normScenario, StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(rule);
                }
                else if (rule.Scope == SyncRuleScope.RouteFolder && !string.IsNullOrEmpty(normRoute) &&
                         string.Equals(key, normRoute, StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(rule);
                }
                else if (rule.Scope == SyncRuleScope.VehicleFolder && normVehicles.Contains(key))
                {
                    matched.Add(rule);
                }
            }

            return matched;
        }

        private static string NormalizeKey(string value)
        {
            return (value ?? string.Empty).Trim().Replace('/', '\\').Trim('\\');
        }
    }
}
