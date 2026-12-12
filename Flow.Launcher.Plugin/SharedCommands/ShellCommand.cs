using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace Flow.Launcher.Plugin.SharedCommands
{
    /// <summary>
    /// Contains methods for running shell commands
    /// </summary>
    public static class ShellCommand
    {
        /// <summary>
        /// Delegate for EnumThreadWindows
        /// </summary>
        /// <param name="hwnd"></param>
        /// <param name="lParam"></param>
        /// <returns></returns>
        public delegate bool EnumThreadDelegate(IntPtr hwnd, IntPtr lParam);

        /// <summary>
        /// Runs a windows command using the provided ProcessStartInfo
        /// </summary>
        /// <param name="processStartInfo"></param>
        /// <returns></returns>
        public static Process RunAsDifferentUser(ProcessStartInfo processStartInfo)
        {
            processStartInfo.Verb = "RunAsUser";
            processStartInfo.UseShellExecute = true;
            return Process.Start(processStartInfo);
        }

        /// <summary>
        /// Runs a windows command using the provided ProcessStartInfo
        /// </summary>
        /// <param name="fileName"></param>
        /// <param name="workingDirectory"></param>
        /// <param name="arguments"></param>
        /// <param name="verb"></param>
        /// <param name="createNoWindow"></param>
        /// <returns></returns>
        public static ProcessStartInfo SetProcessStartInfo(this string fileName, string workingDirectory = "",
            string arguments = "", string verb = "", bool createNoWindow = false)
        {
            var info = new ProcessStartInfo
            {
                FileName = fileName,
                WorkingDirectory = workingDirectory,
                Arguments = arguments,
                Verb = verb,
                CreateNoWindow = createNoWindow
            };

            return info;
        }

        /// <summary>
        /// Runs a windows command using the provided ProcessStartInfo
        /// </summary>
        /// <exception cref="FileNotFoundException">Thrown when unable to find the file specified in the command </exception>
        /// <exception cref="Win32Exception">Thrown when error occurs during the execution of the command </exception>
        public static void Execute(ProcessStartInfo info)
        {
            Execute(Process.Start, info);
        }

        /// <summary>
        /// Runs a windows command using the provided ProcessStartInfo using a custom execute command function
        /// </summary>
        /// <param name="startProcess">allows you to pass in a custom command execution function</param>
        /// <param name="info">allows you to pass in the info that will be passed to startProcess</param>
        /// <exception cref="FileNotFoundException">Thrown when unable to find the file specified in the command </exception>
        /// <exception cref="Win32Exception">Thrown when error occurs during the execution of the command </exception>
        public static void Execute(Func<ProcessStartInfo, Process> startProcess, ProcessStartInfo info)
        {
            using var process = startProcess(info);
        }
    }
}
