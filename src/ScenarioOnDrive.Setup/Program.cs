using System;
using System.Reflection;
using System.Windows.Forms;

namespace ScenarioOnDrive.Setup
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            if (args != null && args.Length > 0 &&
                string.Equals(args[0], "--list-payload", StringComparison.OrdinalIgnoreCase))
            {
                return VerifyAndListPayload();
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new SetupForm());
            return 0;
        }

        private static int VerifyAndListPayload()
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            string[] names = asm.GetManifestResourceNames();
            Array.Sort(names, StringComparer.OrdinalIgnoreCase);

            int foundRequired = 0;
            for (int i = 0; i < names.Length; i++)
            {
                string name = names[i];
                Console.WriteLine(name);
                if (name.StartsWith("BveEx.", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("AtsEx.", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine("ERROR: Forbidden embedded resource: " + name);
                    return 2;
                }
                if (string.Equals(name, SetupEngine.PluginResourceName, StringComparison.Ordinal) ||
                    string.Equals(name, SetupEngine.HelperExeResourceName, StringComparison.Ordinal) ||
                    string.Equals(name, SetupEngine.CoreDllResourceName, StringComparison.Ordinal))
                {
                    foundRequired++;
                }
            }

            if (foundRequired != 3)
            {
                Console.Error.WriteLine("ERROR: Missing required embedded payload resources. Found=" + foundRequired);
                return 1;
            }

            return 0;
        }
    }
}
