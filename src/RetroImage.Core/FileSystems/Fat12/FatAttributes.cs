namespace RetroImage.Core.FileSystems.Fat12;

[Flags]
public enum FatAttributes : byte
{
    None = 0x00,
    ReadOnly = 0x01,
    Hidden = 0x02,
    System = 0x04,
    VolumeLabel = 0x08,
    Directory = 0x10,
    Archive = 0x20,

    /// <summary>Combination that marks a VFAT long-file-name entry.</summary>
    LongName = ReadOnly | Hidden | System | VolumeLabel,
}
