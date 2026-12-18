using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Reloaded.Assembler.Definitions;
using Reloaded.Memory.Buffers;
using Reloaded.Memory.Buffers.Structs;
using Reloaded.Memory.Buffers.Structs.Params;
using static Reloaded.Assembler.Kernel32.Kernel32;

namespace Reloaded.Assembler;

/// <summary>
/// Assembler class allows you to assemble X86 and X64 mnemonics using FASM.
/// </summary>
public unsafe class Assembler : IDisposable
{
    // Address and size of allocation of where the text/mnemonics to be assembled will be stored.
    private object  _lock = new();
    private PrivateAllocation _textAllocation;
    private PrivateAllocation _resultAllocation;
    private bool _disposed;
    private readonly int _textSize;
    private readonly int _resultSize;

    private readonly FasmDelegates.fasm_Assemble   _assembleFunction;
    private readonly FasmDelegates.fasm_GetVersion _getVersionFunction;
    private readonly FasmDelegates.fasm_AssembleFile _assembleFileFunction;

    /* Create the common static members. */

    // FASM is loaded once per process and shared by all instances.
    private static readonly object _loadLock = new();
    private static FasmDelegates.fasm_Assemble   _sharedAssembleFunction;
    private static FasmDelegates.fasm_GetVersion _sharedGetVersionFunction;
    private static FasmDelegates.fasm_AssembleFile _sharedAssembleFileFunction;

    /// <summary>
    /// Creates a new instance of the FASM assembler.
    /// </summary>
    /// <param name="textSize">
    ///     The minimum size of the buffer to be used for passing the
    ///     text to be assembled to FASM Assembler.
    /// </param>
    /// <param name="resultSize">
    ///     The minimum size of the buffer to be used for FASM to return the
    ///     text to be assembled.
    /// </param>
    /// <remarks>
    ///     The FASM dll is loaded by the first instance in the process. The text and result buffers
    ///     are allocated on the first call to Assemble, so an unused instance reserves no memory.
    /// </remarks>
    public Assembler(int textSize = 0x10000, int resultSize = 0x8000)
    {
        LoadFasm();
        _assembleFunction = _sharedAssembleFunction;
        _getVersionFunction = _sharedGetVersionFunction;
        _assembleFileFunction = _sharedAssembleFileFunction;
        _textSize = textSize;
        _resultSize = resultSize;
    }

    /// <summary>
    /// Loads the FASM dll and its functions, if this has not been done yet in this process.
    /// </summary>
    private static void LoadFasm()
    {
        lock (_loadLock)
        {
            if (_sharedAssembleFunction != null)
                return;

            // Get path of FASM dll
            string fasmDllPath = GetFasmDLLPath();
            var fasmDllHandle = LoadLibraryW(fasmDllPath);

            // Throw exception if dll not loaded.
            if (fasmDllHandle == IntPtr.Zero)
                throw new FasmWrapperException("Failed to load FASM dll. The FASM dll pointer from LoadLibraryW is null.");

            // Obtain delegates to FASM functions.
            IntPtr assembleAddress = GetProcAddress(fasmDllHandle, "fasm_Assemble");
            IntPtr getVersionAddress = GetProcAddress(fasmDllHandle, "fasm_GetVersion");
            if (assembleAddress == IntPtr.Zero || getVersionAddress == IntPtr.Zero)
                throw new FasmWrapperException($"The FASM dll at {fasmDllPath} does not export the expected functions.");

            _sharedGetVersionFunction = Marshal.GetDelegateForFunctionPointer<FasmDelegates.fasm_GetVersion>(getVersionAddress);

            IntPtr assembleFileAddress = GetProcAddress(fasmDllHandle, "fasm_AssembleFile");
            if (assembleFileAddress != IntPtr.Zero)
                _sharedAssembleFileFunction = Marshal.GetDelegateForFunctionPointer<FasmDelegates.fasm_AssembleFile>(assembleFileAddress);

            _sharedAssembleFunction = Marshal.GetDelegateForFunctionPointer<FasmDelegates.fasm_Assemble>(assembleAddress);
        }
    }

    /// <summary>
    /// Releases the allocated memory for the assembler.
    /// </summary>
    /// <remarks>
    ///     There is no finalizer: the allocations free themselves when collected. Disposal waits for
    ///     any assembly in progress on another thread, and later calls to Assemble throw.
    /// </remarks>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _textAllocation?.Dispose();
            _resultAllocation?.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Retrieves the version of the internally used FASM assembler DLL.
    /// </summary>
    /// <returns></returns>
    public Version GetVersion()
    {
        // Call the native function to get the version
        int nativeVersion = _getVersionFunction();
            
        // Create and return a managed version object
        return new Version(nativeVersion & 0xff, (nativeVersion >> 16) & 0xff);
    }

    /// <summary>
    /// Assembles a file at a given path.
    /// </summary>
    /// <param name="filePath">The path of the file to be assembled.</param>
    /// <returns>The assembled file.</returns>
    /// <remarks>
    ///     FASM reads the file itself, so <c>include</c> directives are resolved relative to the file's directory.
    ///     If the full path cannot be represented in the system's ANSI code page, or the file starts with a
    ///     byte order mark (which FASM would read as part of the first line), the file's text is assembled
    ///     instead, and includes are then resolved against the current directory and the INCLUDE variable.
    /// </remarks>
    public byte[] AssembleFile(string filePath)
    {
        // Read the lines first; this keeps the previous exceptions for missing files,
        // and they are reported in a FasmException if assembly fails.
        string[] lines = File.ReadAllLines(filePath);
        byte[] pathBytes = _assembleFileFunction != null && !HasByteOrderMark(filePath) ? GetAnsiBytes(Path.GetFullPath(filePath)) : null;
        if (pathBytes == null)
            return Assemble(lines);

        return AssembleCore(pathBytes, true, () => lines, 100);
    }

    /// <summary>
    /// Checks whether a file starts with a byte order mark that <see cref="File.ReadAllLines(string)"/> recognises
    /// (UTF-8, UTF-16 LE/BE or UTF-32 LE/BE). FASM does not skip these, so such files go through the text path,
    /// where the BOM is removed when the file is decoded.
    /// </summary>
    private static bool HasByteOrderMark(string filePath)
    {
        var start = new byte[4];
        int count = 0;
        using (var stream = File.OpenRead(filePath))
        {
            int read;
            while (count < start.Length && (read = stream.Read(start, count, start.Length - count)) > 0)
                count += read;
        }

        if (count >= 3 && start[0] == 0xEF && start[1] == 0xBB && start[2] == 0xBF)
            return true; // UTF-8

        if (count >= 2 && ((start[0] == 0xFF && start[1] == 0xFE) || (start[0] == 0xFE && start[1] == 0xFF)))
            return true; // UTF-16 LE (and UTF-32 LE, which starts the same way) or UTF-16 BE

        return count >= 4 && start[0] == 0x00 && start[1] == 0x00 && start[2] == 0xFE && start[3] == 0xFF; // UTF-32 BE
    }

    /// <summary>
    /// Assembles the given mnemonics.
    /// </summary>
    /// <param name="mnemonics">The mnemonics to assemble, with each line being represented as a string in the array.</param>
    /// <param name="passLimit">The maximum number of passes to perform when assembling data.</param>
    public byte[] Assemble(IEnumerable<string> mnemonics, ushort passLimit = 100)
    {
        string mnemonicsString = String.Join(Environment.NewLine, mnemonics);
        return Assemble(mnemonicsString, passLimit);
    }

    /// <summary>
    /// Assembles the given mnemonics.
    /// </summary>
    /// <param name="mnemonics">The mnemonics to assemble; delimited by new line \n for each new instruction.</param>
    /// <param name="passLimit">The maximum number of passes to perform when assembling data.</param>
    /// <exception cref="FasmWrapperException">Your text to be assembled is too large to fit in the preallocated region for program text.</exception>
    /// <exception cref="FasmException">An error thrown by the native FASM compiler.</exception>
    public byte[] Assemble(string mnemonics, ushort passLimit = 100)
    {
        // Convert Text & Append
        byte[] mnemonicBytes = Encoding.ASCII.GetBytes(mnemonics + "\0");
        return AssembleCore(mnemonicBytes, false, () => mnemonics.Split(new[] { Environment.NewLine }, StringSplitOptions.None), passLimit);
    }

    /// <summary>
    /// Assembles either source text or a source file.
    /// </summary>
    /// <param name="mnemonicBytes">Null terminated ANSI source text, or the full path of the source file if <paramref name="isFile"/> is set.</param>
    /// <param name="isFile">True to have FASM read the source from the file at the path given in <paramref name="mnemonicBytes"/>.</param>
    /// <param name="getMnemonics">Returns the source lines, for the exception thrown when assembly fails.</param>
    /// <param name="passLimit">The maximum number of passes to perform when assembling data.</param>
    private byte[] AssembleCore(byte[] mnemonicBytes, bool isFile, Func<string[]> getMnemonics, ushort passLimit)
    {
        lock (_lock)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(Assembler));

            AllocateBuffers();
            if (mnemonicBytes.Length > _textAllocation.Size)
                throw new FasmWrapperException($"Your supplied array of mnemonics to be assembled is too large ({mnemonicBytes.Length} > {_textAllocation.Size} bytes)." +
                                               "Consider simplifying your code or creating a new Assembler with greater textSize.");

            Memory.Memory.Instance.WriteRaw(_textAllocation.BaseAddress, mnemonicBytes);

            // Assemble and check result.
            var result = isFile
                ? _assembleFileFunction((IntPtr)(void*)_textAllocation.BaseAddress, (IntPtr)(void*)_resultAllocation.BaseAddress, (IntPtr)_resultAllocation.Size, passLimit, IntPtr.Zero)
                : _assembleFunction((IntPtr)(void*)_textAllocation.BaseAddress, (IntPtr)(void*)_resultAllocation.BaseAddress, (IntPtr)_resultAllocation.Size, passLimit, IntPtr.Zero);

            //    As stated in FASMDLL.TXT, at the beginning of the block, the FASM_STATE structure will reside.
            //    It is defined in FASM.ASH. We read it here.
            Memory.Memory.Instance.Read(_resultAllocation.BaseAddress, out FasmState state);

            if (result == FasmResult.Ok)
            {
                byte[] assembledBytes = new byte[state.OutputLength];
                Marshal.Copy((IntPtr)state.OutputData, assembledBytes, 0, assembledBytes.Length);
                return assembledBytes;
            }
                
            // TODO: Make this exception more detailed in time with FASMX64's development.
            /* For now, I still do not know if FASMX64 will ever plan to change the pointer size,
                   so for now, I will opt to not get the line details and/or other more "complex" info. */

            string[] originalMnemonics = getMnemonics();

            // FASM only fills in the error code and error line for FASM_ERROR. Other conditions
            // (out of memory, invalid parameter, code cannot be generated...) leave them unset.
            FasmErrors errorCode = default;
            int lineNumber = 0;
            if (result == FasmResult.Error)
            {
                errorCode = state.ErrorCode;
                if (state.ErrorLine != 0)
                    lineNumber = state.GetLineHeader().LineNumber;
            }

            throw new FasmException(errorCode, result, lineNumber, originalMnemonics);
        }
    }

    /// <summary>
    /// Converts text to null terminated bytes in the system's ANSI code page, which FASM uses for file names.
    /// Returns null if the text cannot be represented in that code page.
    /// </summary>
    private static byte[] GetAnsiBytes(string text)
    {
        IntPtr ansi = Marshal.StringToHGlobalAnsi(text);
        try
        {
            if (Marshal.PtrToStringAnsi(ansi) != text)
                return null;

            int length = 0;
            while (((byte*)ansi)[length] != 0)
                length++;

            var bytes = new byte[length + 1];
            Marshal.Copy(ansi, bytes, 0, bytes.Length);
            return bytes;
        }
        finally
        {
            Marshal.FreeHGlobal(ansi);
        }
    }

    /// <summary>
    /// Retrieves the full path of the FASM dll to load.
    /// </summary>
    /// <remarks>
    ///     Always returns a full path. Given a bare file name, LoadLibraryW searches the current directory
    ///     and PATH too, so a FASM dll planted in either of those could be loaded instead of ours.
    /// </remarks>
    private static string GetFasmDLLPath()
    {
        string fasmDll = IntPtr.Size == 4 ? "FASM.dll" : "FASMX64.dll";

        // Check the directory of this library first, then the application's directory
        // (this library has no location on disk when it is bundled into a single-file app).
        foreach (var directory in new[] { GetExecutingDLLDirectory(), AppContext.BaseDirectory })
        {
            if (string.IsNullOrEmpty(directory))
                continue;

            string path = Path.GetFullPath(Path.Combine(directory, fasmDll));
            if (File.Exists(path))
                return path;
        }

        throw new FasmWrapperException($"Appropriate FASM DLL for X86/64 ({fasmDll}) has not been found in either the library or application directory.");
    }

    /// <summary>
    /// Gets the directory of the currently executing assembly, or null if it was not loaded from a file.
    /// </summary>
    private static string GetExecutingDLLDirectory()
    {
        string location = Assembly.GetExecutingAssembly().Location;
        return string.IsNullOrEmpty(location) ? null : Path.GetDirectoryName(location);
    }

    /// <summary>
    /// Allocates the text and result buffers if they have not been allocated yet. Call under <see cref="_lock"/>.
    /// </summary>
    /// <remarks>
    ///     The FASM dll is already loaded at this point, so its image is mapped before these buffers
    ///     compete with it for low address space.
    /// </remarks>
    private void AllocateBuffers()
    {
        if (_textAllocation == null)
            AllocateText(_textSize);

        if (_resultAllocation == null)
            AllocateResult(_resultSize);
    }

    /// <summary>
    /// Attempts to allocate the memory to store the text to be supplied to FASM assembler.
    /// </summary>
    private void AllocateText(int textSize)
    {
        _textAllocation = Buffers.AllocatePrivateMemory(new BufferAllocatorSettings()
        {
            Size = (uint)textSize,
            MinAddress = 1,
            MaxAddress = Int32.MaxValue
        });
    }

    /// <summary>
    /// Attempts to allocate the memory to store the result received from FASM assembler.
    /// </summary>
    private void AllocateResult(int resultSize)
    {
        _resultAllocation = Buffers.AllocatePrivateMemory(new BufferAllocatorSettings()
        {
            Size = (uint)resultSize,
            MinAddress = 1,
            MaxAddress = Int32.MaxValue
        });
    }
}