using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using CommandLine;

namespace QuantumTunnel
{
    internal static class Flash
    {
        private static readonly string RawFlashDeviceName = "\\\\.\\Xvuc\\Flash";
        private static readonly string FlashDeviceName = "\\\\.\\Xvuc\\FlashFs";

        /// <summary>
        /// Read raw flash image.
        /// </summary>
        /// <param name="outputFile">Filepath to save the flashdump.</param>
        /// <returns>Zero on success, Non-Zero on failure</returns>
        public static int ReadFlashImage(string outputFile)
        {
            return ReadInternal(RawFlashDeviceName, outputFile);
        }

        /// <summary>
        /// Read single file from flash filesystem.
        /// </summary>
        /// <param name="targetFile">Filename of file to read.</param>
        /// <param name="outputFile">Filepath to save the file.</param>
        /// <returns>Zero on success, Non-Zero on failure</returns>
        public static int ReadFlashFsFile(string targetFile, string outputFile)
        {
            string fullpath = FlashDeviceName + "\\" + targetFile;
            return ReadInternal(fullpath, outputFile);
        }

        /// <summary>
        /// Reads from opened DeviceHandle until EOF is signalled.
        /// Data is written to "outputFile.part" first and only renamed to outputFile once the
        /// whole read succeeded, so a failed dump never replaces an existing file.
        /// </summary>
        /// <param name="devicePath">Full device path (e.g. \\.\Xvuc\FlashFs\filename.bin)</param>
        /// <param name="outputFile">Filepath to save the file.</param>
        /// <returns>Zero on success, Non-Zero on failure</returns>
        public static int ReadInternal(string devicePath, string outputFile)
        {
            using SafeFileHandle handle = KernelBase.CreateFile(devicePath, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite, IntPtr.Zero, System.IO.FileMode.Open, System.IO.FileAttributes.Normal, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int openError = Marshal.GetLastWin32Error();
                Console.WriteLine("Failed to get handle to {0}, error: {1}", devicePath, DescribeError(openError));
                return -3;
            }

            string partFile = outputFile + ".part";
            ulong bytesReadTotal = 0;
            bool readFailed = false;
            int readError = 0;
            byte[] buf = new byte[1024 * 1024]; // 1 MB

            try
            {
                using (FileStream fsOutputFile = new FileStream(partFile, FileMode.Create, FileAccess.Write))
                {
                    while (true)
                    {
                        bool success = KernelBase.ReadFile(handle, buf, (uint)buf.Length, out uint numBytesRead, IntPtr.Zero);
                        if (!success)
                        {
                            readError = Marshal.GetLastWin32Error();
                            readFailed = readError != KernelBase.ERROR_HANDLE_EOF;
                            break;
                        }
                        if (numBytesRead == 0)
                        {
                            break;
                        }
                        fsOutputFile.Write(buf, 0, (int)numBytesRead);
                        bytesReadTotal += numBytesRead;
                    }
                }

                if (readFailed)
                {
                    Console.WriteLine("Failed to ReadFile {0} at offset 0x{1:X}, error: {2}", devicePath, bytesReadTotal, DescribeError(readError));
                    if (bytesReadTotal == 0)
                    {
                        File.Delete(partFile);
                    }
                    else
                    {
                        Console.WriteLine("Dump is INCOMPLETE, the {0} bytes read so far were kept in {1}", bytesReadTotal, partFile);
                    }
                    return -4;
                }

                File.Move(partFile, outputFile, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is ArgumentException || ex is NotSupportedException)
            {
                Console.WriteLine("Failed to write {0}: {1}", outputFile, ex.Message);
                if (bytesReadTotal > 0)
                {
                    Console.WriteLine("Data read so far ({0} bytes) may be left in {1}", bytesReadTotal, partFile);
                }
                return -5;
            }

            Console.WriteLine("Read {0} bytes", bytesReadTotal);
            return 0;
        }

        /// <summary>
        /// Formats a Win32 error code, with a hint for the ones commonly hit when dumping flash.
        /// </summary>
        /// <param name="error">Win32 error code</param>
        /// <returns>Printable description</returns>
        private static string DescribeError(int error)
        {
            string hint = error switch
            {
                KernelBase.ERROR_FILE_NOT_FOUND => " (file not found)",
                KernelBase.ERROR_PATH_NOT_FOUND => " (path not found, is this running on SystemOS?)",
                KernelBase.ERROR_ACCESS_DENIED => " (access denied, is the shell elevated to SYSTEM?)",
                KernelBase.ERROR_SHARING_VIOLATION => " (file is mounted or otherwise in use)",
                _ => ""
            };
            return String.Format("0x{0:X}{1}", error, hint);
        }
    }

    internal static class KernelBase
    {
        public const int ERROR_FILE_NOT_FOUND = 2;
        public const int ERROR_PATH_NOT_FOUND = 3;
        public const int ERROR_ACCESS_DENIED = 5;
        public const int ERROR_SHARING_VIOLATION = 32;
        public const int ERROR_HANDLE_EOF = 38;

        [DllImport("kernelbase.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(
        [MarshalAs(UnmanagedType.LPWStr)] string filename,
        [MarshalAs(UnmanagedType.U4)] FileAccess access,
        [MarshalAs(UnmanagedType.U4)] FileShare share,
        IntPtr securityAttributes,
        [MarshalAs(UnmanagedType.U4)] FileMode creationDisposition,
        [MarshalAs(UnmanagedType.U4)] FileAttributes flagsAndAttributes,
        IntPtr templateFile);

        [DllImport("kernelbase.dll", SetLastError = true)]
        public static extern bool ReadFile(SafeFileHandle hFile, [Out] byte[] lpBuffer,
            uint nNumberOfBytesToRead, out uint lpNumberOfBytesRead, IntPtr lpOverlapped);
    }

    class CommandLineOptions
    {
        [Value(index: 0, Required = false, HelpText = "File to dump from FlashFs.")]
        public string TargetFile { get; set; }

        [Option(shortName: 'o', longName: "output", Required = false, HelpText = "Output filepath.")]
        public string OutputFile { get; set; }

        [Option(shortName: 'r', longName: "rawdump", Required = false, HelpText = "Toggle raw flashimage dumping.")]
        public bool DoRawdump { get; set; }
    }

    class QuantumTunnel
    {
        /// <param name="rawdump">Dump full raw flash</param>
        /// <param name="filename">Filename of file to dump from FlashFs</param>
        /// <param name="output">Output filepath</param>
        static int Main(string[] args)
        {
            Console.WriteLine("QuantumTunnel - C# FlashFS Reader");

            var exitCode = Parser.Default.ParseArguments<CommandLineOptions>(args)
                .MapResult(
                    (CommandLineOptions opts) => {
                        if (!String.IsNullOrEmpty(opts.TargetFile) && opts.DoRawdump)
                        {
                            Console.WriteLine("Error: Provide either a filename or the rawdump flag, not both!");
                            return -2;
                        }
                        else if (!String.IsNullOrEmpty(opts.TargetFile))
                        {
                            return Flash.ReadFlashFsFile(opts.TargetFile, opts.OutputFile ?? opts.TargetFile);
                        }
                        else if (opts.DoRawdump)
                        {
                            return Flash.ReadFlashImage(opts.OutputFile ?? "flash.bin");
                        }
                        else
                        {
                            Console.WriteLine("Error: Neither filename or rawdump flag provided!");
                            return -2;
                        }
                    },
                    errors => {
                        if (errors.IsHelp() || errors.IsVersion())
                        {
                            return 0;
                        }
                        Console.WriteLine("Error parsing arguments! Use --help!");
                        return -1;
                    });

            return exitCode;
        }
    }

}
