using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace StreamioSetup.Core;

/// <summary>The encoding of redirected command output, for both the writer and the reader.</summary>
public static class OemEncoding
{
    public static Encoding Get()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var codePage = CultureInfo.CurrentCulture.TextInfo.OEMCodePage;
        // Languages without an OEM code page report a placeholder.
        if (codePage <= 1) codePage = (int)GetOEMCP();
        // Encoding.GetEncoding would write a byte order mark for UTF-8.
        return codePage == 65001 ? new UTF8Encoding(false) : Encoding.GetEncoding(codePage);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetOEMCP();
}
