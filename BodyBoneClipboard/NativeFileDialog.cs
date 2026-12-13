using System;
using System.Runtime.InteropServices;

namespace UnifiedClipboard
{
    /// <summary>
    /// 原生 Win32 文件对话框。
    ///
    /// 为什么不用 KKAPI 的 OpenFileDialog：那个在 Studio 里经常拿不到前台窗口句柄，
    /// 对话框会跑到游戏窗口后面。LightClip 里同一套 comdlg32 实现真机验证可用，
    /// 这里照搬（同样的 filter 转义、同样的 256 字符缓冲填充技巧）。
    ///
    /// 不用 System.Windows.Forms：net35 下要额外引用，且 Unity 里装 WinForms 消息泵
    /// 会干扰 IMGUI。
    /// </summary>
    internal static class NativeFileDialog
    {
        private const string FILTER = "UnifiedClipboard XML (*.xml)\0*.xml\0All Files (*.*)\0*.*\0";

        /// <summary>返回选中的文件绝对路径；用户取消返回 null。</summary>
        public static string OpenFile(string title, string initialDir, string defaultPattern)
        {
            try
            {
                var ofn = new WinOpenFileName();
                ofn.title = title ?? "Open";
                ofn.initialDir = initialDir ?? "";
                ofn.filter = FILTER;
                // comdlg32 在 OFN_EXPLORER 下会"记住"上次路径；把完整路径预填进 file
                // 缓冲区可以强制它从 initialDir 开始（见 skill §1）。
                string seed = string.IsNullOrEmpty(initialDir)
                    ? (defaultPattern ?? "*.xml")
                    : System.IO.Path.Combine(initialDir, defaultPattern ?? "*.xml");
                ofn.file = seed.PadRight(256, '\0');
                ofn.maxFile = 256;
                ofn.defExt = "xml";

                if (!GetOpenFileName(ofn)) return null;
                string picked = ofn.file;
                int nul = picked.IndexOf('\0');
                if (nul >= 0) picked = picked.Substring(0, nul);
                return string.IsNullOrEmpty(picked) ? null : picked;
            }
            catch
            {
                return null;
            }
        }

        [DllImport("comdlg32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern bool GetOpenFileName([In, Out] WinOpenFileName ofn);

        [DllImport("comdlg32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        private static extern bool GetSaveFileName([In, Out] WinSaveFileName ofn);

        /// <summary>
        /// 另存为对话框。返回用户填写的完整路径；取消返回 null。
        /// 同名文件系统会自己问"是否替换"（OFN_OVERWRITEPROMPT），不需要我们处理。
        /// </summary>
        public static string SaveFile(string title, string initialDir, string defaultName)
        {
            try
            {
                var ofn = new WinSaveFileName();
                ofn.title = title ?? "Save";
                ofn.initialDir = initialDir ?? "";
                ofn.filter = FILTER;
                string seed = string.IsNullOrEmpty(initialDir)
                    ? (defaultName ?? "export.xml")
                    : System.IO.Path.Combine(initialDir, defaultName ?? "export.xml");
                ofn.file = seed.PadRight(256, '\0');
                ofn.maxFile = 256;
                ofn.defExt = "xml";

                if (!GetSaveFileName(ofn)) return null;
                string picked = ofn.file;
                int nul = picked.IndexOf('\0');
                if (nul >= 0) picked = picked.Substring(0, nul);
                if (string.IsNullOrEmpty(picked)) return null;
                // 用户没打扩展名时补上（defExt 在部分系统上不生效）
                if (!picked.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
                    && System.IO.Path.GetExtension(picked).Length == 0)
                    picked += ".xml";
                return picked;
            }
            catch
            {
                return null;
            }
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class WinSaveFileName
        {
            public int structSize = Marshal.SizeOf(typeof(WinSaveFileName));
            public IntPtr dlgOwner = IntPtr.Zero;
            public IntPtr instance = IntPtr.Zero;
            public string filter;
            public string customFilter = null;
            public int maxCustFilter = 0;
            public int filterIndex = 0;
            public string file = new string(new char[256]);
            public int maxFile = 256;
            public string fileTitle = null;
            public int maxFileTitle = 0;
            public string initialDir = null;
            public string title = null;
            // OFN_OVERWRITEPROMPT(0x2) | OFN_PATHMUSTEXIST(0x800) | OFN_HIDEREADONLY(0x4) | OFN_EXPLORER(0x80000)
            public int flags = 0x00000002 | 0x00000800 | 0x00000004 | 0x00080000;
            public short fileOffset = 0;
            public short fileExtension = 0;
            public string defExt = "xml";
            public IntPtr custData = IntPtr.Zero;
            public IntPtr hook = IntPtr.Zero;
            public string templateName = null;
            public IntPtr reservedPtr = IntPtr.Zero;
            public int reservedInt = 0;
            public int flagsEx = 0;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private class WinOpenFileName
        {
            public int structSize = Marshal.SizeOf(typeof(WinOpenFileName));
            public IntPtr dlgOwner = IntPtr.Zero;
            public IntPtr instance = IntPtr.Zero;
            public string filter;
            public string customFilter = null;
            public int maxCustFilter = 0;
            public int filterIndex = 0;
            public string file = new string(new char[256]);
            public int maxFile = 256;
            public string fileTitle = null;
            public int maxFileTitle = 0;
            public string initialDir = null;
            public string title = null;
            // OFN_FILEMUSTEXIST(0x1000) | OFN_PATHMUSTEXIST(0x800) | OFN_HIDEREADONLY(0x4) | OFN_EXPLORER(0x80000)
            public int flags = 0x00001000 | 0x00000800 | 0x00000004 | 0x00080000;
            public short fileOffset = 0;
            public short fileExtension = 0;
            public string defExt = "xml";
            public IntPtr custData = IntPtr.Zero;
            public IntPtr hook = IntPtr.Zero;
            public string templateName = null;
            public IntPtr reservedPtr = IntPtr.Zero;
            public int reservedInt = 0;
            public int flagsEx = 0;
        }
    }
}
