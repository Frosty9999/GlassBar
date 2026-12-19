using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace GlassBar
{
    /// <summary>
    /// Opens files in a given app the way Explorer's "Open with" menu does: it asks Windows which apps are
    /// registered for the file type, picks the dock's app among them and lets it open the files with its own
    /// registered command. This is the only way that works for Store-packaged apps (Notepad, Paint, Photos,
    /// Media Player on Windows 11), whose programs refuse to be started directly with file arguments.
    /// </summary>
    internal static class AppActivation
    {
        /// <summary>Runs <paramref name="work"/> on its own STA thread; opening an app can take a few seconds.</summary>
        public static void RunInBackground(Action work)
        {
            Thread thread = new Thread(() =>
            {
                try
                {
                    work();
                }
                catch (Exception)
                {
                    // Opening files must never take the dock down.
                }
            })
            {
                IsBackground = true,
                Name = "GlassBar open files"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        /// <summary>
        /// Opens the files with the app's "Open with" entry. The app is found by program path (or, for a program
        /// inside a Store package, by package), else by name. False if the app isn't registered for the file type.
        /// Call on an STA thread.
        /// </summary>
        public static bool OpenWithHandler(string appPath, string appName, IReadOnlyList<string> files)
        {
            if (files == null || files.Count == 0)
            {
                return false;
            }

            string extension = Path.GetExtension(files[0]);
            if (string.IsNullOrEmpty(extension) || Directory.Exists(files[0]))
            {
                return false; // folders and files without a type have no "Open with" list
            }

            if (SHAssocEnumHandlers(extension, 0, out IEnumAssocHandlers handlers) != 0 || handlers == null)
            {
                return false;
            }

            IAssocHandler match = null;
            IAssocHandler byName = null;
            try
            {
                while (handlers.Next(1, out IAssocHandler handler, out uint fetched) == 0 && fetched == 1 && handler != null)
                {
                    handler.GetName(out string handlerPath);
                    handler.GetUIName(out string handlerName);

                    if (SameApp(appPath, handlerPath))
                    {
                        match = handler;
                        break;
                    }

                    if (byName == null && !string.IsNullOrEmpty(appName) &&
                        string.Equals(handlerName, appName, StringComparison.OrdinalIgnoreCase))
                    {
                        byName = handler;
                        continue;
                    }

                    Marshal.ReleaseComObject(handler);
                }

                match ??= byName;
                return match != null && Invoke(match, files);
            }
            finally
            {
                if (match != null)
                {
                    Marshal.ReleaseComObject(match);
                }

                if (byName != null && !ReferenceEquals(byName, match))
                {
                    Marshal.ReleaseComObject(byName);
                }

                Marshal.ReleaseComObject(handlers);
            }
        }

        /// <summary>Same program, or two programs from the same Store package.</summary>
        private static bool SameApp(string appPath, string handlerPath)
        {
            if (string.IsNullOrEmpty(appPath) || string.IsNullOrEmpty(handlerPath))
            {
                return false;
            }

            if (string.Equals(AppPaths.Canonical(handlerPath), AppPaths.Canonical(appPath), StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            string package = PackageFolder(appPath);
            return package != null && string.Equals(package, PackageFolder(handlerPath), StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>"Microsoft.WindowsNotepad_..._8wekyb3d8bbwe" for a path inside C:\Program Files\WindowsApps, else null.</summary>
        private static string PackageFolder(string path)
        {
            const string marker = @"\WindowsApps\";
            int at = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (at < 0)
            {
                return null;
            }

            string rest = path.Substring(at + marker.Length);
            int slash = rest.IndexOf('\\');
            string folder = slash > 0 ? rest.Substring(0, slash) : rest;

            // Ignore the version, so an updated package still matches: Name_Version_Arch__PublisherId.
            int first = folder.IndexOf('_');
            int publisher = folder.LastIndexOf("__", StringComparison.Ordinal);
            return first > 0 && publisher > first ? folder.Substring(0, first) + folder.Substring(publisher) : folder;
        }

        /// <summary>Hands the files to the handler, one call per folder (a shell data object holds one folder's items).</summary>
        private static bool Invoke(IAssocHandler handler, IReadOnlyList<string> files)
        {
            bool any = false;
            foreach (IGrouping<string, string> folder in files.GroupBy(f => Path.GetDirectoryName(f) ?? "", StringComparer.OrdinalIgnoreCase))
            {
                any |= InvokeForFolder(handler, folder.Key, folder.ToList());
            }

            return any;
        }

        private static bool InvokeForFolder(IAssocHandler handler, string folder, List<string> files)
        {
            IntPtr folderPidl = ILCreateFromPathW(folder);
            List<IntPtr> pidls = files.Select(ILCreateFromPathW).Where(p => p != IntPtr.Zero).ToList();
            IntPtr dataObject = IntPtr.Zero;
            try
            {
                if (folderPidl == IntPtr.Zero || pidls.Count == 0)
                {
                    return false;
                }

                // Each file as an ID relative to its folder: the last part of its full ID.
                IntPtr[] children = pidls.Select(ILFindLastID).ToArray();
                Guid iid = IID_IDataObject;
                if (SHCreateDataObject(folderPidl, (uint)children.Length, children, IntPtr.Zero, ref iid, out dataObject) != 0)
                {
                    return false;
                }

                return handler.Invoke(dataObject) == 0;
            }
            finally
            {
                if (dataObject != IntPtr.Zero)
                {
                    Marshal.Release(dataObject);
                }

                foreach (IntPtr pidl in pidls)
                {
                    ILFree(pidl);
                }

                if (folderPidl != IntPtr.Zero)
                {
                    ILFree(folderPidl);
                }
            }
        }

        /// <summary>
        /// Store apps only: asks Windows to open the files in the app by its app ID. A last resort, because many apps
        /// (including Notepad, Paint and Photos on Windows 11) don't accept it. Call on an STA thread.
        /// </summary>
        public static bool ActivateForFiles(string appUserModelId, IReadOnlyList<string> files)
        {
            if (string.IsNullOrEmpty(appUserModelId) || files == null || files.Count == 0)
            {
                return false;
            }

            List<IntPtr> pidls = files.Select(ILCreateFromPathW).Where(p => p != IntPtr.Zero).ToList();
            IntPtr itemArray = IntPtr.Zero;
            try
            {
                if (pidls.Count == 0 || SHCreateShellItemArrayFromIDLists((uint)pidls.Count, pidls.ToArray(), out itemArray) != 0)
                {
                    return false;
                }

                IApplicationActivationManager manager = (IApplicationActivationManager)new ApplicationActivationManager();
                try
                {
                    return manager.ActivateForFile(appUserModelId, itemArray, "open", out _) == 0;
                }
                finally
                {
                    Marshal.ReleaseComObject(manager);
                }
            }
            catch (Exception)
            {
                return false;
            }
            finally
            {
                if (itemArray != IntPtr.Zero)
                {
                    Marshal.Release(itemArray);
                }

                foreach (IntPtr pidl in pidls)
                {
                    ILFree(pidl);
                }
            }
        }

        /// <summary>True for a program inside a Store package (C:\Program Files\WindowsApps\...).</summary>
        public static bool IsPackagedPath(string path) => !string.IsNullOrEmpty(path) && PackageFolder(path) != null;

        #region Interop

        private static readonly Guid IID_IDataObject = new Guid("0000010e-0000-0000-C000-000000000046");

        [ComImport, Guid("F04061AC-1659-4a3f-A954-775AA57FC083"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAssocHandler
        {
            [PreserveSig] int GetName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            [PreserveSig] int GetUIName([MarshalAs(UnmanagedType.LPWStr)] out string name);
            [PreserveSig] int GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] out string path, out int index);
            [PreserveSig] int IsRecommended();
            [PreserveSig] int MakeDefault([MarshalAs(UnmanagedType.LPWStr)] string description);
            [PreserveSig] int Invoke(IntPtr dataObject);
        }

        [ComImport, Guid("973810ae-9599-4b88-9e4d-6ee98c9552da"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IEnumAssocHandlers
        {
            [PreserveSig] int Next(uint count, out IAssocHandler handler, out uint fetched);
        }

        [ComImport, Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C")]
        private class ApplicationActivationManager { }

        [ComImport, Guid("2e941141-7f97-4756-ba1d-9decde894a3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IApplicationActivationManager
        {
            [PreserveSig]
            int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
                                    [MarshalAs(UnmanagedType.LPWStr)] string arguments, int options, out uint processId);

            [PreserveSig]
            int ActivateForFile([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId, IntPtr itemArray,
                                [MarshalAs(UnmanagedType.LPWStr)] string verb, out uint processId);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern int SHAssocEnumHandlers(string extension, int filter, out IEnumAssocHandlers handlers);

        [DllImport("shell32.dll")]
        private static extern int SHCreateDataObject(IntPtr pidlFolder, uint count, IntPtr[] pidls, IntPtr inner, ref Guid riid, out IntPtr dataObject);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr ILCreateFromPathW(string path);

        [DllImport("shell32.dll")]
        private static extern void ILFree(IntPtr pidl);

        [DllImport("shell32.dll")]
        private static extern IntPtr ILFindLastID(IntPtr pidl);

        [DllImport("shell32.dll")]
        private static extern int SHCreateShellItemArrayFromIDLists(uint count, IntPtr[] pidls, out IntPtr itemArray);

        #endregion
    }
}
