// Copyright (c) Microsoft Corporation
// The Microsoft Corporation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using Microsoft.PowerToys.Settings.UI.Library.Utilities;

namespace ManagedCommon
{
    public static class Logger
    {
        private static readonly object WriteLock = new object();

        public static string CurrentLogFile { get; private set; }

        // applicationLogPath is a relative path such as "\\MouseWithoutBorders\\Logs"; logs go below the settings root.
        public static void InitializeLogger(string applicationLogPath, bool isLocalLow = false)
        {
            string dir = Path.Combine(Helper.SettingsRoot(), applicationLogPath.Trim('\\', '/'));
            Directory.CreateDirectory(dir);
            CurrentLogFile = Path.Combine(dir, "Log_" + DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log");
        }

        public static void LogError(string message, [CallerMemberName] string memberName = "", [CallerFilePath] string sourceFilePath = "", [CallerLineNumber] int sourceLineNumber = 0)
            => Write("Error", message, memberName, sourceFilePath, sourceLineNumber);

        public static void LogError(string message, Exception ex, [CallerMemberName] string memberName = "", [CallerFilePath] string sourceFilePath = "", [CallerLineNumber] int sourceLineNumber = 0)
            => Write("Error", ex == null ? message : message + Environment.NewLine + ex, memberName, sourceFilePath, sourceLineNumber);

        public static void LogWarning(string message, [CallerMemberName] string memberName = "", [CallerFilePath] string sourceFilePath = "", [CallerLineNumber] int sourceLineNumber = 0)
            => Write("Warning", message, memberName, sourceFilePath, sourceLineNumber);

        public static void LogInfo(string message, [CallerMemberName] string memberName = "", [CallerFilePath] string sourceFilePath = "", [CallerLineNumber] int sourceLineNumber = 0)
            => Write("Info", message, memberName, sourceFilePath, sourceLineNumber);

        public static void LogTrace([CallerMemberName] string memberName = "", [CallerFilePath] string sourceFilePath = "", [CallerLineNumber] int sourceLineNumber = 0)
            => Write("Trace", string.Empty, memberName, sourceFilePath, sourceLineNumber);

        [Conditional("DEBUG")]
        public static void LogDebug(string message, [CallerMemberName] string memberName = "", [CallerFilePath] string sourceFilePath = "", [CallerLineNumber] int sourceLineNumber = 0)
            => Write("Debug", message, memberName, sourceFilePath, sourceLineNumber);

        private static void Write(string level, string message, string memberName, string sourceFilePath, int sourceLineNumber)
        {
            string line = string.Format(CultureInfo.InvariantCulture, "[{0:HH:mm:ss.fff}] {1} {2}:{3} {4}{5}", DateTime.Now, level, Path.GetFileName(sourceFilePath), sourceLineNumber, memberName + ": " + message, Environment.NewLine);
            Trace.Write(line);
            if (CurrentLogFile == null)
            {
                return;
            }

            try
            {
                lock (WriteLock)
                {
                    File.AppendAllText(CurrentLogFile, line);
                }
            }
            catch (IOException)
            {
                // Logging must never take the app down; the Trace output above still has the line.
            }
        }
    }
}
