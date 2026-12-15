using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace OpenModulePlatform.HostAgent.Sentinel
{
    // Sentinel's SCM recovery can restart it after exit code 100. Reserve each attempt
    // on disk before asking SCM so a restart cannot replenish the same boot's budget.
    internal sealed class StartAttemptLedger
    {
        private readonly string path;
        private readonly DateTime bootUtc;
        private readonly string serviceNamePrefix;
        private readonly Dictionary<string, (int Count, DateTime LastUtc)> attempts =
            new Dictionary<string, (int Count, DateTime LastUtc)>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> currentBootLines = new List<string>();
        private bool currentBoot;
        private bool rewriteRequired;

        public StartAttemptLedger(string path, DateTime bootUtc,
            string serviceNamePrefix = SentinelSettings.DefaultServiceNamePrefix)
        {
            this.path = path;
            this.bootUtc = bootUtc;
            this.serviceNamePrefix = serviceNamePrefix;
            try
            {
                using (var reader = File.OpenText(path))
                {
                    var header = reader.ReadLine() ?? throw new InvalidDataException("Missing Sentinel start-attempt boot timestamp.");
                    currentBoot = ReadTime(header) == bootUtc;
                    if (!currentBoot) return;

                    for (var line = reader.ReadLine(); line != null; line = reader.ReadLine())
                    {
                        var fields = line.Split(' ');
                        if (fields.Length != 2 || string.IsNullOrWhiteSpace(fields[0]))
                            throw new InvalidDataException("Invalid Sentinel start-attempt state.");
                        var lastUtc = ReadTime(fields[1]);
                        if (!SentinelPolicy.IsAgent(fields[0], serviceNamePrefix))
                        {
                            // A prefix change makes these entries stale, not corrupt.
                            rewriteRequired = true;
                            continue;
                        }
                        var previous = Get(fields[0]);
                        attempts[fields[0]] = (previous.Count + 1, lastUtc);
                        currentBootLines.Add(line);
                    }
                }
            }
            catch (FileNotFoundException)
            {
                // A fresh ledger gets its header when the first attempt is reserved.
                return;
            }
        }

        public (int Count, DateTime LastUtc) Get(string serviceName)
        {
            attempts.TryGetValue(serviceName, out var value);
            return value;
        }

        public void Reserve(string serviceName, DateTime nowUtc)
        {
            var line = serviceName + " " + nowUtc.Ticks.ToString(CultureInfo.InvariantCulture);
            using (var stream = new FileStream(path, currentBoot && !rewriteRequired ? FileMode.Append : FileMode.Create, FileAccess.Write))
            using (var writer = new StreamWriter(stream))
            {
                if (!currentBoot || rewriteRequired)
                {
                    writer.WriteLine(bootUtc.Ticks.ToString(CultureInfo.InvariantCulture));
                    foreach (var existingLine in currentBootLines) writer.WriteLine(existingLine);
                }
                writer.WriteLine(line);
                writer.Flush();
                stream.Flush(true);
            }
            currentBootLines.Add(line);
            currentBoot = true;
            rewriteRequired = false;
            var previous = Get(serviceName);
            attempts[serviceName] = (previous.Count + 1, nowUtc);
        }

        private static DateTime ReadTime(string text)
        {
            if (!long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                || ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks)
                throw new InvalidDataException("Invalid Sentinel start-attempt timestamp.");
            return new DateTime(ticks, DateTimeKind.Utc);
        }
    }
}
