using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace AssetStudio.PInvoke
{
    public static class DllLoader
    {

        public static void PreloadDll(string dllName)
        {
            var dllDir = GetDirectedDllDirectory();

            // Not using OperatingSystem.Platform.
            // See: https://www.mono-project.com/docs/faq/technical/#how-to-detect-the-execution-platform
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Win32.LoadDll(dllDir, dllName);
            }
            else
            {
                Posix.LoadDll(dllDir, dllName);
            }
        }

        private static string GetDirectedDllDirectory()
        {
            // Process.MainModule points at the dotnet host executable, not the app. The app's
            // managed entry assembly is what we want to anchor the x64/ subdirectory to.
            var baseDir = AppContext.BaseDirectory;

            var subDir = Environment.Is64BitProcess ? "x64" : "x86";
            var candidate = Path.Combine(baseDir, subDir);

            // .NET's default DllImport search does NOT include AppContext.BaseDirectory on Linux
            // when the .so lives in a sub-directory. It DOES try the assembly's own directory
            // as a last resort, so we ALSO copy there if missing — keeps DllImport working.
            var dllName = "Texture2DDecoderNative"; // the only one we preload
            var flatSo = Path.Combine(baseDir, $"lib{dllName}.so");
            var nestedSo = Path.Combine(candidate, $"lib{dllName}.so");
            if (!File.Exists(flatSo) && File.Exists(nestedSo))
            {
                try { File.Copy(nestedSo, flatSo); } catch { /* best-effort */ }
            }
            // Reverse direction: prefer the source-of-truth native/ tree if present at the repo root.
            var repoNative = Path.GetFullPath(Path.Combine(baseDir, "..", "..", "..", "..", "native", "linux", subDir));
            var repoSo = Path.Combine(repoNative, $"lib{dllName}.so");
            if (File.Exists(repoSo))
            {
                if (!File.Exists(flatSo))
                {
                    try { File.Copy(repoSo, flatSo); } catch { }
                }
                if (!File.Exists(nestedSo))
                {
                    try { Directory.CreateDirectory(candidate); File.Copy(repoSo, nestedSo); } catch { }
                }
            }

            return candidate;
        }

        private static class Win32
        {

            internal static void LoadDll(string dllDir, string dllName)
            {
                var dllFileName = $"{dllName}.dll";
                var directedDllPath = Path.Combine(dllDir, dllFileName);

                // Specify SEARCH_DLL_LOAD_DIR to load dependent libraries located in the same platform-specific directory.
                var hLibrary = LoadLibraryEx(directedDllPath, IntPtr.Zero, LOAD_LIBRARY_SEARCH_DEFAULT_DIRS | LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR);

                if (hLibrary == IntPtr.Zero)
                {
                    var errorCode = Marshal.GetLastWin32Error();
                    var exception = new Win32Exception(errorCode);

                    throw new DllNotFoundException(exception.Message, exception);
                }
            }

            // HMODULE LoadLibraryExA(LPCSTR lpLibFileName, HANDLE hFile, DWORD dwFlags);
            // HMODULE LoadLibraryExW(LPCWSTR lpLibFileName, HANDLE hFile, DWORD dwFlags);
            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern IntPtr LoadLibraryEx(string lpLibFileName, IntPtr hFile, uint dwFlags);

            private const uint LOAD_LIBRARY_SEARCH_DEFAULT_DIRS = 0x1000;
            private const uint LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR = 0x100;

        }

        private static class Posix
        {
            // glibc 2.34+ merged libdl into libc; the standalone "libdl" soname no longer exists.
            // On net5.0+ dlopen/dlerror are resolved from libc directly (works on both old and
            // new glibc). The net472/netstandard2.0 legs have no System.Runtime.InteropServices.
            // NativeLibrary, so they keep upstream's libdl DllImport -- on glibc 2.34+ the libdl
            // stub forwards to libc, so resolution still succeeds there. (CI's net472 leg is a
            // Windows artifact; the DllImport path is only ever exercised on Linux/OSX Mono.)

#if NET5_0_OR_GREATER
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate IntPtr DlOpenDelegate([MarshalAs(UnmanagedType.LPStr)] string fileName, int flags);

            [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
            private delegate IntPtr DlErrorDelegate();

            private static DlOpenDelegate _dlopen;
            private static DlErrorDelegate _dlerror;

            static Posix()
            {
                _dlopen = Lookup<DlOpenDelegate>("dlopen");
                _dlerror = Lookup<DlErrorDelegate>("dlerror");
            }

            private static T Lookup<T>(string name) where T : Delegate
            {
                foreach (var libName in new[] { "libc.so.6", "libc" })
                {
                    if (!NativeLibrary.TryLoad(libName, typeof(Posix).Assembly, null, out var lib))
                        continue;
                    if (NativeLibrary.TryGetExport(lib, name, out var ptr))
                        return Marshal.GetDelegateForFunctionPointer<T>(ptr);
                }
                throw new NotSupportedException($"Could not resolve {name} from libc.");
            }

            private static IntPtr Dlopen(string path, int flags) => _dlopen(path, flags);
            private static IntPtr Dlerror() => _dlerror();
#else
            // OSX and most Linux OS use LP64 so `int` is still 32-bit even on 64-bit platforms.
            // void *dlopen(const char *filename, int flag);
            [DllImport("libdl", EntryPoint = "dlopen")]
            private static extern IntPtr DlOpen([MarshalAs(UnmanagedType.LPStr)] string fileName, int flags);

            // char *dlerror(void);
            [DllImport("libdl", EntryPoint = "dlerror")]
            private static extern IntPtr DlError();

            private static IntPtr Dlopen(string path, int flags) => DlOpen(path, flags);
            private static IntPtr Dlerror() => DlError();
#endif

            internal static void LoadDll(string dllDir, string dllName)
            {
                string dllExtension;

                if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
                {
                    dllExtension = ".so";
                }
                else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
                {
                    dllExtension = ".dylib";
                }
                else
                {
                    throw new NotSupportedException();
                }

                var dllFileName = $"lib{dllName}{dllExtension}";
                var directedDllPath = Path.Combine(dllDir, dllFileName);

                const int ldFlags = RTLD_NOW | RTLD_GLOBAL;
                var hLibrary = Dlopen(directedDllPath, ldFlags);

                if (hLibrary == IntPtr.Zero)
                {
                    var pErrStr = Dlerror();
                    var errorMessage = Marshal.PtrToStringAnsi(pErrStr);
                    throw new DllNotFoundException($"{dllName}: {errorMessage}");
                }
            }

            private const int RTLD_LAZY = 0x1;
            private const int RTLD_NOW = 0x2;
            private const int RTLD_GLOBAL = 0x100;
        }

    }
}
