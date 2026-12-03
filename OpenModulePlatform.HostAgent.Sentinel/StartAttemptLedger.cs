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
        private bool currentBoot;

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
                        if (fields.Length != 2 || !SentinelPolicy.IsAgent(fields[0], serviceNamePrefix))
                            throw new InvalidDataException("Invalid Sentinel start-attempt state.");
                        var previous = Get(fields[0]);
                        attempts[fields[0]] = (previous.Count + 1, ReadTime(fields[1]));
                    }
                }
            }
            catch (FileNotFoundException) { }
        }

        public (int Count, DateTime LastUtc) Get(string serviceName)
        {
            attempts.TryGetValue(serviceName, out var value);
            return value;
        }

        public void Reserve(string serviceName, DateTime nowUtc)
        {
            using (var stream = new FileStream(path, currentBoot ? FileMode.Append : FileMode.Create, FileAccess.Write))
            using (var writer = new StreamWriter(stream))
            {
                if (!currentBoot) writer.WriteLine(bootUtc.Ticks.ToString(CultureInfo.InvariantCulture));
                writer.WriteLine(serviceName + " " + nowUtc.Ticks.ToString(CultureInfo.InvariantCulture));
                writer.Flush();
                stream.Flush(true);
            }
            currentBoot = true;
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
