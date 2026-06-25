using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace OcrCapture
{
    /// <summary>
    /// Управление автозагрузкой через ярлык (.lnk) в системной папке «Автозагрузка».
    /// Реестр НЕ используется — только ярлык. Ярлык создаётся через WScript.Shell
    /// (поздняя COM-привязка), поэтому дополнительные ссылки в проект не нужны.
    /// </summary>
    internal static class StartupShortcut
    {
        private const string ShortcutName = "OCR Capture.lnk";

        private static string Folder => Environment.GetFolderPath(Environment.SpecialFolder.Startup);
        private static string ShortcutPath => Path.Combine(Folder, ShortcutName);

        /// <summary>Есть ли ярлык в автозагрузке.</summary>
        public static bool Exists => File.Exists(ShortcutPath);

        /// <summary>Создать ярлык в папке автозагрузки.</summary>
        public static void Enable()
        {
            string exe = ExePath();
            string dir = Path.GetDirectoryName(exe) ?? string.Empty;

            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
                throw new InvalidOperationException("Компонент WScript.Shell недоступен в системе.");

            object shell = Activator.CreateInstance(shellType);
            try
            {
                object sc = shellType.InvokeMember("CreateShortcut",
                    BindingFlags.InvokeMethod, null, shell, new object[] { ShortcutPath });
                Type scType = sc.GetType();
                scType.InvokeMember("TargetPath", BindingFlags.SetProperty, null, sc, new object[] { exe });
                scType.InvokeMember("WorkingDirectory", BindingFlags.SetProperty, null, sc, new object[] { dir });
                scType.InvokeMember("IconLocation", BindingFlags.SetProperty, null, sc, new object[] { exe + ",0" });
                scType.InvokeMember("Description", BindingFlags.SetProperty, null, sc, new object[] { "OCR Capture" });
                scType.InvokeMember("Save", BindingFlags.InvokeMethod, null, sc, null);
            }
            finally
            {
                if (shell != null) Marshal.ReleaseComObject(shell);
            }
        }

        /// <summary>Удалить ярлык из папки автозагрузки.</summary>
        public static void Disable()
        {
            if (File.Exists(ShortcutPath)) File.Delete(ShortcutPath);
        }

        private static string ExePath()
        {
            try
            {
                var mod = System.Diagnostics.Process.GetCurrentProcess().MainModule;
                if (mod != null && !string.IsNullOrEmpty(mod.FileName)) return mod.FileName;
            }
            catch { }
            var entry = Assembly.GetEntryAssembly();
            return entry != null ? entry.Location : Assembly.GetExecutingAssembly().Location;
        }
    }
}
