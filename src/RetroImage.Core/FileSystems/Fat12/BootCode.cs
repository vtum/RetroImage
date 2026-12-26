using System.Text;

namespace RetroImage.Core.FileSystems.Fat12;

/// <summary>
/// Minimal x86 real-mode boot code placed after the extended BPB (offset 0x3E).
/// It prints a "non-system disk" message, waits for a key and calls INT 19h to
/// reboot — the same behaviour as a disk formatted without /S.
/// </summary>
public static class BootCode
{
    public const int CodeOffset = 0x3E;

    private const string Message = "\r\nNon-system disk (formatted by RetroImage)\r\nReplace and press any key to reboot\r\n";

    public static void WriteNonBootableStub(Span<byte> bootSector)
    {
        // Jump over the BPB to the code.
        bootSector[0] = 0xEB;
        bootSector[1] = CodeOffset - 2;
        bootSector[2] = 0x90;

        int messageOffset = CodeOffset + 34;
        ushort messageAddress = (ushort)(0x7C00 + messageOffset);
        byte[] code =
        [
            0xFA,                                       // cli
            0x31, 0xC0,                                 // xor ax,ax
            0x8E, 0xD8,                                 // mov ds,ax
            0x8E, 0xD0,                                 // mov ss,ax
            0xBC, 0x00, 0x7C,                           // mov sp,7C00h
            0xFB,                                       // sti
            0xBE, (byte)messageAddress, (byte)(messageAddress >> 8), // mov si,msg
            // print:
            0xAC,                                       // lodsb
            0x08, 0xC0,                                 // or al,al
            0x74, 0x09,                                 // jz done
            0xB4, 0x0E,                                 // mov ah,0Eh
            0xBB, 0x07, 0x00,                           // mov bx,0007h
            0xCD, 0x10,                                 // int 10h
            0xEB, 0xF2,                                 // jmp print
            // done:
            0x31, 0xC0,                                 // xor ax,ax
            0xCD, 0x16,                                 // int 16h (wait key)
            0xCD, 0x19,                                 // int 19h (reboot)
        ];
        code.CopyTo(bootSector[CodeOffset..]);

        var msg = Encoding.ASCII.GetBytes(Message + "\0");
        msg.CopyTo(bootSector[messageOffset..]);

        bootSector[510] = 0x55;
        bootSector[511] = 0xAA;
    }
}
