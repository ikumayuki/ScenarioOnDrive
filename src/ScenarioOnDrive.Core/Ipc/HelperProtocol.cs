using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace ScenarioOnDrive.Core.Ipc
{
    public static class HelperResultStatus
    {
        public const string OpenScenario = "openScenario";
        public const string Cancelled = "cancelled";
        public const string Error = "error";
    }

    [DataContract]
    public sealed class HelperResultMessage
    {
        [DataMember(Name = "status")]
        public string Status { get; set; } = HelperResultStatus.Cancelled;

        [DataMember(Name = "scenarioLocalPath")]
        public string ScenarioLocalPath { get; set; } = string.Empty;

        [DataMember(Name = "sessionDirectory")]
        public string SessionDirectory { get; set; } = string.Empty;

        [DataMember(Name = "scenarioDriveFileId")]
        public string ScenarioDriveFileId { get; set; } = string.Empty;

        [DataMember(Name = "scenarioDrivePath")]
        public string ScenarioDrivePath { get; set; } = string.Empty;

        [DataMember(Name = "routeFolderPath")]
        public string RouteFolderPath { get; set; } = string.Empty;

        [DataMember(Name = "vehicleFolderPaths")]
        public List<string> VehicleFolderPaths { get; set; } = new List<string>();

        [DataMember(Name = "errorMessage")]
        public string ErrorMessage { get; set; } = string.Empty;
    }

    public sealed class HelperCommandArgs
    {
        public bool IsCleanupWatchdog { get; set; }
        public int OwnerPid { get; set; }
        public string SessionId { get; set; } = string.Empty;
        public string SessionDirectory { get; set; } = string.Empty;
        public bool Is64BitTarget { get; set; } = true;
        public string ResultFilePath { get; set; } = string.Empty;
        public string ResyncScenarioPath { get; set; } = string.Empty;
        public string ResyncMode { get; set; } = string.Empty; // "vehicle" | "route" | "both"
        public string DataDirectory { get; set; } = string.Empty;

        public static HelperCommandArgs Parse(string[] args)
        {
            var parsed = new HelperCommandArgs();
            if (args == null) return parsed;

            for (int i = 0; i < args.Length; i++)
            {
                string key = args[i];
                string val = i + 1 < args.Length ? args[i + 1] : string.Empty;

                switch (key.ToLowerInvariant())
                {
                    case "--cleanup-after-pid":
                        parsed.IsCleanupWatchdog = true;
                        int cPid;
                        if (int.TryParse(val, out cPid)) parsed.OwnerPid = cPid;
                        i++;
                        break;
                    case "--owner-pid":
                        int oPid;
                        if (int.TryParse(val, out oPid)) parsed.OwnerPid = oPid;
                        i++;
                        break;
                    case "--session-id":
                        parsed.SessionId = val;
                        i++;
                        break;
                    case "--session-dir":
                        parsed.SessionDirectory = val;
                        i++;
                        break;
                    case "--is64":
                        bool is64;
                        if (bool.TryParse(val, out is64)) parsed.Is64BitTarget = is64;
                        i++;
                        break;
                    case "--result-file":
                        parsed.ResultFilePath = val;
                        i++;
                        break;
                    case "--resync-scenario-path":
                        parsed.ResyncScenarioPath = val;
                        i++;
                        break;
                    case "--resync-mode":
                        parsed.ResyncMode = val;
                        i++;
                        break;
                    case "--data-dir":
                        parsed.DataDirectory = val;
                        i++;
                        break;
                }
            }
            return parsed;
        }
    }
}
