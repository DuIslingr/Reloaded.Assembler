using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Reloaded.Assembler.Definitions;
using Xunit;

namespace Reloaded.Assembler.Tests
{
    public class Assemble
    {
        /*
         * This test file only tests three simple things:
         * - GetVersion
         * - Assemble
         * - Assemble (Bad Mnemonics)
         * - Assemble (Out of Text Memory) || Checked because this library takes responsibility for this.
         * - Dispose
         *
         * An assumption is made that FASM is stable ;)
         */

        [Fact]
        public void GetVersion()
        {
            // TODO: Remember to change version every time you update FASM.
            var asm = new Assembler();
            Version version = asm.GetVersion();
            Assert.Equal(1, version.Major);
            Assert.Equal(73, version.Minor);
        }

        [Fact]
        public void AssembleMnemonics()
        {
            var asm = new Assembler();
            string[] mnemonics = new[]
            {
                "use32",
                "jmp dword [0x123456]"
            };

            byte[] actual = asm.Assemble(mnemonics);
            byte[] expected = { 0xFF, 0x25, 0x56, 0x34, 0x12, 0x00 };
            Assert.Equal(expected, actual);
            asm.Dispose();
        }

        [Fact]
        public void ConcurrentAssembleMnemonics()
        {
            int numThreads = 100;
            var threads = new Thread[numThreads];

            for (int x = 0; x < numThreads; x++)
            {
                threads[x] = new Thread(() =>
                {
                    for (int y = 0; y < 4; y++)
                    {
                        AssembleMnemonics();
                    }
                });
                threads[x].Start();
            }

            foreach (var thread in threads)
                thread.Join();
        }

        [Fact]
        public void AssemblerSpam()
        {
            // The purpose of this test is to check for bad disposal/memory
            // allocation/deallocation synchronization problems.
            for (int x = 0; x < 5000; x++)
            {
                AssembleMnemonics();
            }
        }

        [Fact]
        public void AssembleException()
        {
            var asm = new Assembler();
            string[] mnemonics = new[]
            {
                "use32",
                "jmp [0x123456]" // Missing operand size.
            };

            var ex = Assert.Throws<FasmException>(() => asm.Assemble(mnemonics));

            // Confirm exception details.
            Assert.Equal(FasmResult.Error, ex.Result);
            Assert.Equal(mnemonics, ex.Mnemonics);
            Assert.Equal(2, ex.Line);
            Assert.Equal(FasmErrors.OperandSizeNotSpecified, ex.ErrorCode);
        }

        [Fact]
        public void AssembleOutOfResultMemory()
        {
            // The output does not fit in FASM's working memory. FASM reports this as a
            // condition with no error line, which must still surface as a FasmException.
            using var asm = new Assembler();
            string[] mnemonics = new[]
            {
                "use32",
                "db 0x1000000 dup 0"
            };

            var ex = Assert.Throws<FasmException>(() => asm.Assemble(mnemonics));
            Assert.Equal(FasmResult.OutOfMemory, ex.Result);
            Assert.Equal(0, ex.Line);
        }

        [Fact]
        public void AssembleRespectsPassLimit()
        {
            // Resolving the forward reference needs more than one pass.
            using var asm = new Assembler();
            string[] mnemonics = new[]
            {
                "use32",
                "jmp target",
                "times 200 nop",
                "target:"
            };

            Assert.Throws<FasmException>(() => asm.Assemble(mnemonics, 1));
            Assert.Throws<FasmException>(() => asm.Assemble(string.Join(Environment.NewLine, mnemonics), 1));
            asm.Assemble(mnemonics);
        }

        [Fact]
        public void AssembleFileResolvesIncludesNextToTheFile()
        {
            string directory = Path.Combine(Path.GetTempPath(), "Reloaded.Assembler.Tests." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                File.WriteAllText(Path.Combine(directory, "main.asm"), "use32\r\ninclude 'part.inc'\r\n");
                File.WriteAllText(Path.Combine(directory, "part.inc"), "jmp dword [0x123456]\r\n");

                using var asm = new Assembler();
                byte[] actual = asm.AssembleFile(Path.Combine(directory, "main.asm"));
                byte[] expected = { 0xFF, 0x25, 0x56, 0x34, 0x12, 0x00 };
                Assert.Equal(expected, actual);
            }
            finally
            {
                Directory.Delete(directory, true);
            }
        }

        [Theory]
        [InlineData("utf-8")]
        [InlineData("utf-16")]
        [InlineData("utf-16BE")]
        [InlineData("utf-32")]
        [InlineData("utf-32BE")]
        public void AssembleFileAcceptsAByteOrderMark(string encodingName)
        {
            string path = Path.Combine(Path.GetTempPath(), "Reloaded.Assembler.Tests." + Guid.NewGuid().ToString("N") + ".asm");
            try
            {
                // WriteAllText writes the encoding's BOM first.
                File.WriteAllText(path, "db 1\r\n", System.Text.Encoding.GetEncoding(encodingName));

                using var asm = new Assembler();
                Assert.Equal(new byte[] { 0x01 }, asm.AssembleFile(path));
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Fact]
        public void AssembleAfterDisposeThrows()
        {
            var asm = new Assembler();
            asm.Assemble("use32\njmp dword [0x123456]");
            asm.Dispose();
            asm.Dispose();

            Assert.Throws<ObjectDisposedException>(() => asm.Assemble("use32\njmp dword [0x123456]"));
        }

        [Fact]
        public void AssembleFile()
        {
            var asm = new Assembler();
            var exe64 = asm.AssembleFile("PE64DEMO.ASM");
            var exe32 = asm.AssembleFile("PEDEMO.ASM");
        }

        [Fact]
        public void AssembleOutOfTextMemory()
        {
            // Text and return buffer size will be rounded up.
            var asm = new Assembler(0x0, 0x0);

            // Create a huge thing to assemble.
            List<string> mnemonics = new List<string>(10000);

            mnemonics.Add("use32");
            for (int x = 0; x < 9999; x++)
                mnemonics.Add("jmp dword [0x123456]");

            Assert.Throws<FasmWrapperException>(() => { asm.Assemble(mnemonics.ToArray()); });
        }
    }
}
