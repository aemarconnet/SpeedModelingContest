using System.Reflection;

namespace Smc.Core
{
    public static class AppInfo
    {
        /// <summary>Product version, e.g. "0.1.0".</summary>
        public static string Version
        {
            get
            {
                var info = typeof(AppInfo).Assembly
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
                // Strip any "+commit" suffix the SDK appends.
                var plus = info.IndexOf('+');
                return plus > 0 ? info.Substring(0, plus) : info;
            }
        }
    }
}
