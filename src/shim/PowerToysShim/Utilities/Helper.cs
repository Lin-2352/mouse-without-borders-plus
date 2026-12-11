// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.IO;
using System.IO.Abstractions;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace Microsoft.PowerToys.Settings.UI.Library.Utilities
{
    public static class Helper
    {
        public const string AppFolderName = "MouseWithoutBordersPlus";

        public static readonly IFileSystem FileSystem = new FileSystem();

        // Set by the service launcher so a LocalSystem process can find the interactive user's data.
        public static string UserLocalAppDataPath { get; set; } = string.Empty;

        public static string LocalApplicationDataFolder()
        {
            WindowsIdentity currentUser = WindowsIdentity.GetCurrent();
            SecurityIdentifier localSystemSID = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            if (currentUser.User.Equals(localSystemSID) && UserLocalAppDataPath != string.Empty)
            {
                return UserLocalAppDataPath;
            }

            return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        }

        // Settings live in %APPDATA%\MouseWithoutBordersPlus (or under the user path given to a LocalSystem process).
        public static string SettingsRoot()
        {
            string baseFolder = UserLocalAppDataPath != string.Empty && LocalApplicationDataFolder() == UserLocalAppDataPath
                ? UserLocalAppDataPath
                : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(baseFolder, AppFolderName);
        }

        public static string ModuleFolder(string moduleName) => Path.Combine(SettingsRoot(), moduleName);

        public static IFileSystemWatcher GetFileWatcher(string moduleName, string fileName, Action onChangedCallback, IFileSystem fileSystem = null)
        {
            fileSystem ??= FileSystem;

            var path = ModuleFolder(moduleName);
            if (!fileSystem.Directory.Exists(path))
            {
                fileSystem.Directory.CreateDirectory(path);
            }

            var watcher = fileSystem.FileSystemWatcher.New();
            watcher.Path = path;
            watcher.Filter = fileName;
            watcher.NotifyFilter = NotifyFilters.LastWrite;
            watcher.EnableRaisingEvents = true;

            watcher.Changed += (o, e) => onChangedCallback();

            return watcher;
        }

        // Windows key as reported by HotkeySettings (VK_LWIN/VK_RWIN combined).
        public static readonly uint VirtualKeyWindows = 0x104;

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKeyW(uint code, uint mapType);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetKeyNameTextW(int lParam, StringBuilder name, int size);

        public static string GetKeyName(uint key)
        {
            if (key == VirtualKeyWindows)
            {
                return "Win";
            }

            uint scan = MapVirtualKeyW(key, 0);
            var name = new StringBuilder(64);
            return scan != 0 && GetKeyNameTextW((int)(scan << 16), name, name.Capacity) > 0 ? name.ToString() : string.Empty;
        }

        public static uint GetKeyValue(string key)
        {
            for (uint code = 1; code < 256; code++)
            {
                if (string.Equals(GetKeyName(code), key, StringComparison.OrdinalIgnoreCase))
                {
                    return code;
                }
            }

            return 0;
        }
    }
}
