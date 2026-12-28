using System.ComponentModel;
using System.Runtime.InteropServices;

namespace OpenModulePlatform.Auth.Services;

/// <summary>
/// Reads the local server's domain trusts and the domain routing information for
/// each trusted forest. The optional forest lookups are additive: a failure there
/// leaves the direct trust list usable instead of rejecting every direct trust.
/// </summary>
internal static class WindowsDomainTrustReader
{
    private const uint DomainInForest = 0x0001;
    private const uint DomainDirectOutbound = 0x0002;
    private const uint DomainTreeRoot = 0x0004;
    private const uint DomainPrimary = 0x0008;
    private const uint TrustAttributeForestTransitive = 0x0008;
    private const uint DsDirectoryServiceRequired = 0x00000010;
    private const uint DsReturnDnsName = 0x40000000;

    internal static IReadOnlyCollection<string> ReadTrustedDomainNames()
        => ReadTrustedDomainNames(ReadDomainTrustSnapshot);

    internal static IReadOnlyCollection<string> ReadTrustedDomainNames(
        Func<WindowsDomainTrustSnapshot> readSnapshot)
    {
        var snapshot = readSnapshot();
        return MergeDomainNames(snapshot.DirectDomainNames, snapshot.ForestDomainNames);
    }

    private static WindowsDomainTrustSnapshot ReadDomainTrustSnapshot()
    {
        var localTrusts = ReadDomainTrusts(
            null,
            DomainInForest | DomainDirectOutbound | DomainTreeRoot | DomainPrimary);

        var forestRoot = localTrusts.FirstOrDefault(trust =>
            (trust.Flags & DomainTreeRoot) != 0 &&
            !string.IsNullOrWhiteSpace(trust.DnsName))?.DnsName;
        var forestRootServer = forestRoot is null ? null : TryFindDomainController(forestRoot);

        var allDirectTrusts = new List<DomainTrustEntry>(localTrusts);
        if (forestRootServer is not null)
        {
            try
            {
                allDirectTrusts.AddRange(ReadDomainTrusts(forestRootServer, DomainDirectOutbound));
            }
            catch (Win32Exception)
            {
                // A child-domain member can still use its local trust list when
                // the forest root is temporarily unavailable. Subsequent forest
                // lookups use the local server instead of the unavailable root.
                forestRootServer = null;
            }
        }

        var directNames = allDirectTrusts.SelectMany(trust => trust.Names);
        var forestNames = new List<string>();
        var forestTrusts = allDirectTrusts
            .Where(trust =>
                (trust.TrustAttributes & TrustAttributeForestTransitive) != 0 &&
                !string.IsNullOrWhiteSpace(trust.DnsName))
            .GroupBy(trust => trust.DnsName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First());

        foreach (var trust in forestTrusts)
        {
            try
            {
                forestNames.AddRange(ReadForestTrustNames(forestRootServer, trust.DnsName!));
            }
            catch (Win32Exception)
            {
                // External trusts and an unavailable forest-routing lookup need
                // no additional names. Directly trusted domains remain allowed.
            }
        }

        return new WindowsDomainTrustSnapshot(
            MergeDomainNames(directNames),
            MergeDomainNames(forestNames));
    }

    internal sealed record WindowsDomainTrustSnapshot(
        IReadOnlyCollection<string> DirectDomainNames,
        IReadOnlyCollection<string> ForestDomainNames);

    internal static IReadOnlyCollection<string> MergeDomainNames(
        params IEnumerable<string>[] nameSets)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in nameSets.SelectMany(set => set))
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                names.Add(name.Trim());
            }
        }

        return names.ToArray();
    }

    private static IReadOnlyList<DomainTrustEntry> ReadDomainTrusts(string? serverName, uint flags)
    {
        var error = DsEnumerateDomainTrusts(serverName, flags, out var domains, out var domainCount);
        if (error != 0)
        {
            throw new Win32Exception((int)error);
        }

        try
        {
            var result = new List<DomainTrustEntry>();
            var size = Marshal.SizeOf<DomainTrust>();
            for (var index = 0; index < (int)domainCount; index++)
            {
                var trust = Marshal.PtrToStructure<DomainTrust>(IntPtr.Add(domains, index * size));
                result.Add(new DomainTrustEntry(
                    Marshal.PtrToStringUni(trust.NetbiosDomainName),
                    Marshal.PtrToStringUni(trust.DnsDomainName),
                    trust.Flags,
                    trust.TrustAttributes));
            }

            return result;
        }
        finally
        {
            _ = NetApiBufferFree(domains);
        }
    }

    private static string? TryFindDomainController(string forestRoot)
    {
        var error = DsGetDcName(
            null,
            forestRoot,
            IntPtr.Zero,
            null,
            DsDirectoryServiceRequired | DsReturnDnsName,
            out var domainControllerInfo);
        if (error != 0)
        {
            return null;
        }

        try
        {
            var info = Marshal.PtrToStructure<DomainControllerInfo>(domainControllerInfo);
            return Marshal.PtrToStringUni(info.DomainControllerName)?.TrimStart('\\');
        }
        finally
        {
            _ = NetApiBufferFree(domainControllerInfo);
        }
    }

    private static IReadOnlyCollection<string> ReadForestTrustNames(
        string? serverName,
        string trustedDomainName)
    {
        var error = DsGetForestTrustInformation(serverName, trustedDomainName, 0, out var forestTrustInfo);
        if (error != 0)
        {
            throw new Win32Exception((int)error);
        }

        try
        {
            var info = Marshal.PtrToStructure<ForestTrustInformation>(forestTrustInfo);
            var names = new List<string>();
            for (var index = 0; index < (int)info.RecordCount; index++)
            {
                var recordPointer = Marshal.ReadIntPtr(info.Records, index * IntPtr.Size);
                var record = Marshal.PtrToStructure<ForestTrustRecord>(recordPointer);
                switch (record.ForestTrustType)
                {
                    case ForestTrustRecordType.TopLevelName:
                        AddIfPresent(names, ReadUnicodeString(record.ForestTrustData.TopLevelName));
                        break;
                    case ForestTrustRecordType.DomainInfo:
                        AddIfPresent(names, ReadUnicodeString(record.ForestTrustData.DomainInfo.DnsName));
                        AddIfPresent(names, ReadUnicodeString(record.ForestTrustData.DomainInfo.NetbiosName));
                        break;
                }
            }

            return names;
        }
        finally
        {
            _ = NetApiBufferFree(forestTrustInfo);
        }
    }

    private static string? ReadUnicodeString(LsaUnicodeString value)
        => value.Buffer != IntPtr.Zero && value.Length > 0
            ? Marshal.PtrToStringUni(value.Buffer, value.Length / sizeof(char))
            : null;

    private static void AddIfPresent(ICollection<string> names, string? name)
    {
        if (!string.IsNullOrWhiteSpace(name))
        {
            names.Add(name);
        }
    }

    private sealed record DomainTrustEntry(
        string? NetbiosName,
        string? DnsName,
        uint Flags,
        uint TrustAttributes)
    {
        internal IEnumerable<string> Names
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(NetbiosName))
                {
                    yield return NetbiosName;
                }

                if (!string.IsNullOrWhiteSpace(DnsName))
                {
                    yield return DnsName;
                }
            }
        }
    }

    // Layout of DS_DOMAIN_TRUSTSW.
    [StructLayout(LayoutKind.Sequential)]
    private struct DomainTrust
    {
        public IntPtr NetbiosDomainName;
        public IntPtr DnsDomainName;
        public uint Flags;
        public uint ParentIndex;
        public uint TrustType;
        public uint TrustAttributes;
        public IntPtr DomainSid;
        public Guid DomainGuid;
    }

    // Layout of DOMAIN_CONTROLLER_INFOW. Only the first field is consumed.
    [StructLayout(LayoutKind.Sequential)]
    private struct DomainControllerInfo
    {
        public IntPtr DomainControllerName;
        public IntPtr DomainControllerAddress;
        public uint DomainControllerAddressType;
        public Guid DomainGuid;
        public IntPtr DomainName;
        public IntPtr DnsForestName;
        public uint Flags;
        public IntPtr DcSiteName;
        public IntPtr ClientSiteName;
    }

    // Layout of LSA_FOREST_TRUST_INFORMATION.
    [StructLayout(LayoutKind.Sequential)]
    private struct ForestTrustInformation
    {
        public uint RecordCount;
        public IntPtr Records;
    }

    // Layout of LSA_FOREST_TRUST_RECORD and its ForestTrustData union.
    [StructLayout(LayoutKind.Sequential)]
    private struct ForestTrustRecord
    {
        public uint Flags;
        public ForestTrustRecordType ForestTrustType;
        public long Time;
        public ForestTrustData ForestTrustData;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct ForestTrustData
    {
        [FieldOffset(0)]
        public LsaUnicodeString TopLevelName;

        [FieldOffset(0)]
        public ForestTrustDomainInfo DomainInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ForestTrustDomainInfo
    {
        public IntPtr Sid;
        public LsaUnicodeString DnsName;
        public LsaUnicodeString NetbiosName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LsaUnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    private enum ForestTrustRecordType
    {
        TopLevelName = 0,
        TopLevelNameExcluded = 1,
        DomainInfo = 2
    }

    // CodeQL cs/unmanaged-code: kept - Windows exposes domain and forest trust routing through these APIs.
    [DllImport("netapi32.dll", EntryPoint = "DsEnumerateDomainTrustsW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint DsEnumerateDomainTrusts(
        [MarshalAs(UnmanagedType.LPWStr)] string? serverName,
        uint flags,
        out IntPtr domains,
        out uint domainCount);

    // CodeQL cs/unmanaged-code: kept - a forest-root controller is required when the server is in a child domain.
    [DllImport("netapi32.dll", EntryPoint = "DsGetDcNameW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint DsGetDcName(
        [MarshalAs(UnmanagedType.LPWStr)] string? computerName,
        [MarshalAs(UnmanagedType.LPWStr)] string domainName,
        IntPtr domainGuid,
        [MarshalAs(UnmanagedType.LPWStr)] string? siteName,
        uint flags,
        out IntPtr domainControllerInfo);

    // CodeQL cs/unmanaged-code: kept - this API returns both top-level names and child-domain routing records.
    [DllImport("netapi32.dll", EntryPoint = "DsGetForestTrustInformationW", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint DsGetForestTrustInformation(
        [MarshalAs(UnmanagedType.LPWStr)] string? serverName,
        [MarshalAs(UnmanagedType.LPWStr)] string trustedDomainName,
        uint flags,
        out IntPtr forestTrustInfo);

    // CodeQL cs/unmanaged-code: kept - every native trust buffer must be released by its matching API.
    [DllImport("netapi32.dll", EntryPoint = "NetApiBufferFree", ExactSpelling = true, CharSet = CharSet.None)]
    private static extern uint NetApiBufferFree(IntPtr buffer);
}
