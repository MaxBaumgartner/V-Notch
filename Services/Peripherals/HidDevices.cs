using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace VNotch.Services.Peripherals;

/// <summary>One top-level collection of a HID device, as Windows lists it (a USB interface can have several).</summary>
internal sealed record HidCollectionInfo(string Path, ushort VendorId, ushort ProductId, ushort UsagePage, ushort Usage,
    int InputLength, int FeatureLength);

/// <summary>Finds and opens HID collections: plain hid.dll and SetupAPI, nothing else.</summary>
internal static partial class HidDevices
{
    private const uint DigcfPresent = 0x02, DigcfDeviceInterface = 0x10;
    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000;
    private const uint FileShareReadWrite = 0x03, OpenExisting = 3, FileFlagOverlapped = 0x40000000;
    private const int HidpStatusSuccess = 0x00110000;

    /// <summary>Every present collection of the given device(s); opening for this asks for no access at all.</summary>
    public static List<HidCollectionInfo> Find(ushort vendorId, IReadOnlyCollection<ushort> productIds)
    {
        var found = new List<HidCollectionInfo>();
        HidD_GetHidGuid(out Guid guid);
        IntPtr set = SetupDiGetClassDevsW(ref guid, IntPtr.Zero, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return found;
        try
        {
            var data = new SpDeviceInterfaceData { CbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
            string vendor = $"vid_{vendorId:x4}";
            for (uint i = 0; SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, i, ref data); i++)
            {
                string? path = InterfacePath(set, ref data);
                if (path == null || !path.Contains(vendor, StringComparison.OrdinalIgnoreCase)) continue;
                if (Describe(path, vendorId, productIds) is { } info) found.Add(info);
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
        return found;
    }

    /// <summary>Opens a collection for feature reports (read and write) or, overlapped, for reading input reports.</summary>
    public static SafeFileHandle Open(string path, bool forEvents) =>
        CreateFileW(path, forEvents ? GenericRead : GenericRead | GenericWrite, FileShareReadWrite, IntPtr.Zero, OpenExisting,
            forEvents ? FileFlagOverlapped : 0, IntPtr.Zero);

    /// <summary>SET_REPORT (feature), padded to the collection's longest feature report as Windows wants it.</summary>
    public static bool SetFeature(SafeFileHandle handle, ReadOnlySpan<byte> report, int featureLength)
    {
        var buffer = new byte[Math.Max(featureLength, report.Length)];
        report.CopyTo(buffer);
        return HidD_SetFeature(handle, buffer, buffer.Length);
    }

    /// <summary>GET_REPORT (feature) of one report ID with that report's own length; null when the device did not answer.</summary>
    public static byte[]? GetFeature(SafeFileHandle handle, byte reportId, int reportLength)
    {
        var buffer = new byte[reportLength];
        buffer[0] = reportId;
        return HidD_GetFeature(handle, buffer, buffer.Length) ? buffer : null;
    }

    public static FileStream InputStream(SafeFileHandle handle, int inputLength) =>
        new(handle, FileAccess.Read, Math.Max(1, inputLength), isAsync: true);

    private static HidCollectionInfo? Describe(string path, ushort vendorId, IReadOnlyCollection<ushort> productIds)
    {
        using var handle = CreateFileW(path, 0, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        var attributes = new HiddAttributes { Size = Marshal.SizeOf<HiddAttributes>() };
        if (!HidD_GetAttributes(handle, ref attributes) || attributes.VendorId != vendorId || !productIds.Contains(attributes.ProductId))
            return null;
        if (!HidD_GetPreparsedData(handle, out IntPtr preparsed)) return null;
        try
        {
            if (HidP_GetCaps(preparsed, out HidpCaps caps) != HidpStatusSuccess) return null;
            return new HidCollectionInfo(path, attributes.VendorId, attributes.ProductId, caps.UsagePage, caps.Usage,
                caps.InputReportByteLength, caps.FeatureReportByteLength);
        }
        finally
        {
            HidD_FreePreparsedData(preparsed);
        }
    }

    private static unsafe string? InterfacePath(IntPtr set, ref SpDeviceInterfaceData data)
    {
        SetupDiGetDeviceInterfaceDetailW(set, ref data, IntPtr.Zero, 0, out int size, IntPtr.Zero);
        if (size <= 4) return null;
        IntPtr detail = Marshal.AllocHGlobal(size);
        try
        {
            // SP_DEVICE_INTERFACE_DETAIL_DATA_W: a DWORD size (8 on x64, padding included), then the path.
            Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
            if (!SetupDiGetDeviceInterfaceDetailW(set, ref data, detail, size, out _, IntPtr.Zero)) return null;
            return new string((char*)IntPtr.Add(detail, 4).ToPointer());
        }
        finally
        {
            Marshal.FreeHGlobal(detail);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public int CbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HiddAttributes
    {
        public int Size;
        public ushort VendorId;
        public ushort ProductId;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct HidpCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        public fixed ushort Reserved[17];
        public fixed ushort Counts[10];
    }

    [LibraryImport("hid.dll")]
    private static partial void HidD_GetHidGuid(out Guid guid);

    [LibraryImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool HidD_GetAttributes(SafeFileHandle device, ref HiddAttributes attributes);

    [LibraryImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr preparsed);

    [LibraryImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool HidD_FreePreparsedData(IntPtr preparsed);

    [LibraryImport("hid.dll")]
    private static partial int HidP_GetCaps(IntPtr preparsed, out HidpCaps caps);

    [LibraryImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool HidD_SetFeature(SafeFileHandle device, byte[] buffer, int length);

    [LibraryImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static partial bool HidD_GetFeature(SafeFileHandle device, byte[] buffer, int length);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    private static partial IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr parent, uint flags);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid guid, uint index, ref SpDeviceInterfaceData data);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref SpDeviceInterfaceData data, IntPtr detail, int size,
        out int required, IntPtr info);

    [LibraryImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetupDiDestroyDeviceInfoList(IntPtr set);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags,
        IntPtr template);
}
