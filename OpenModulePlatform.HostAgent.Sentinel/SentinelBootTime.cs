using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;

namespace OpenModulePlatform.HostAgent.Sentinel
{
    internal static class SentinelBootTime
    {
        internal static DateTime? Read(Func<DateTime?> query, Action<string> writeWarning)
        {
            try
            {
                return query();
            }
            catch (Exception ex) when (ex is ManagementException || ex is COMException
                || ex is UnauthorizedAccessException || ex is ArgumentException)
            {
                var warning = "Sentinel could not read the Windows boot time (" + ex.GetType().Name
                    + "). Automatic HostAgent start recovery requires a confirmed boot time.";
                try
                {
                    writeWarning(warning);
                }
                catch (Win32Exception)
                {
                    // A failed Event Log write must not interrupt normal monitoring.
                    Trace.TraceWarning(warning);
                }
                return null;
            }
        }
    }
}
