using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace testing_in_app.Services
{
    public sealed record PrinterInfoItem(
        string Name,
        string DriverName,
        string PortName,
        string StatusText,
        bool IsHealthy,
        bool IsDefault,
        uint JobsCount,
        string Location,
        string Comment,
        string ShareName);

    /// <summary>
    /// Queries locally installed and network printers via Windows Spooler (winspool.drv).
    /// </summary>
    public static class PrinterInfoService
    {
        public static Task<List<PrinterInfoItem>> GetPrintersAsync() => Task.Run(GetPrinters);

        private static List<PrinterInfoItem> GetPrinters()
        {
            var result = new List<PrinterInfoItem>();
            string defaultPrinter = GetDefaultPrinterName();

            const uint flags = PRINTER_ENUM_LOCAL | PRINTER_ENUM_CONNECTIONS;
            EnumPrintersW(flags, null, 2, IntPtr.Zero, 0, out uint cbNeeded, out uint cReturned);
            if (cbNeeded == 0)
                return result;

            IntPtr buffer = Marshal.AllocHGlobal((int)cbNeeded);
            try
            {
                if (!EnumPrintersW(flags, null, 2, buffer, cbNeeded, out _, out cReturned))
                    return result;

                int structSize = Marshal.SizeOf<PRINTER_INFO_2>();
                for (int i = 0; i < cReturned; i++)
                {
                    IntPtr ptr = IntPtr.Add(buffer, i * structSize);
                    var info = Marshal.PtrToStructure<PRINTER_INFO_2>(ptr);
                    string name = info.pPrinterName ?? string.Empty;
                    var (statusText, isHealthy) = FormatPrinterStatus(info.Status);

                    result.Add(new PrinterInfoItem(
                        Name: name,
                        DriverName: string.IsNullOrWhiteSpace(info.pDriverName) ? "—" : info.pDriverName,
                        PortName: string.IsNullOrWhiteSpace(info.pPortName) ? "—" : info.pPortName,
                        StatusText: statusText,
                        IsHealthy: isHealthy,
                        IsDefault: string.Equals(name, defaultPrinter, StringComparison.OrdinalIgnoreCase),
                        JobsCount: info.cJobs,
                        Location: string.IsNullOrWhiteSpace(info.pLocation) ? "Local" : info.pLocation,
                        Comment: string.IsNullOrWhiteSpace(info.pComment) ? string.Empty : info.pComment,
                        ShareName: string.IsNullOrWhiteSpace(info.pShareName) ? "Not shared" : info.pShareName));
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }

            result.Sort((a, b) =>
            {
                int defCmp = b.IsDefault.CompareTo(a.IsDefault);
                return defCmp != 0 ? defCmp : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            });

            return result;
        }

        private static string GetDefaultPrinterName()
        {
            uint len = 0;
            GetDefaultPrinterW(null, ref len);
            if (len == 0)
                return string.Empty;

            var sb = new StringBuilder((int)len);
            return GetDefaultPrinterW(sb, ref len) ? sb.ToString() : string.Empty;
        }

        private static (string Text, bool Healthy) FormatPrinterStatus(uint status)
        {
            if (status == 0)
                return ("Ready", true);

            var parts = new List<string>();
            if ((status & 0x00000001) != 0) parts.Add("Paused");
            if ((status & 0x00000002) != 0) parts.Add("Error");
            if ((status & 0x00000010) != 0) parts.Add("Paper Jam");
            if ((status & 0x00000020) != 0) parts.Add("Paper Out");
            if ((status & 0x00000080) != 0) parts.Add("Offline");
            if ((status & 0x00000400) != 0) parts.Add("Printing");
            if ((status & 0x00001000) != 0) parts.Add("Not Available");

            if (parts.Count == 0)
                return ($"Status 0x{status:X}", true);

            bool healthy = (status & (0x00000002 | 0x00000010 | 0x00000020 | 0x00000080 | 0x00001000)) == 0;
            return (string.Join(", ", parts), healthy);
        }

        private const uint PRINTER_ENUM_LOCAL = 0x00000002;
        private const uint PRINTER_ENUM_CONNECTIONS = 0x00000004;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct PRINTER_INFO_2
        {
            public string pServerName;
            public string pPrinterName;
            public string pShareName;
            public string pPortName;
            public string pDriverName;
            public string pComment;
            public string pLocation;
            public IntPtr pDevMode;
            public string pSepFile;
            public string pPrintProcessor;
            public string pDatatype;
            public string pParameters;
            public IntPtr pSecurityDescriptor;
            public uint Attributes;
            public uint Priority;
            public uint DefaultPriority;
            public uint StartTime;
            public uint UntilTime;
            public uint Status;
            public uint cJobs;
            public uint AveragePPM;
        }

        [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumPrintersW(
            uint Flags,
            string? Name,
            uint Level,
            IntPtr pPrinterEnum,
            uint cbBuf,
            out uint pcbNeeded,
            out uint pcReturned);

        [DllImport("winspool.drv", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetDefaultPrinterW(StringBuilder? pszBuffer, ref uint pcchBuffer);
    }
}
