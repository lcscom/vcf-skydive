namespace Skydive.Policy;

/// <summary>Access masks as Windows applies them to files: generic bits (GENERIC_WRITE …, common in inherited
/// ACEs) mapped to the file rights they grant, and a readable name instead of a raw number like -536805376.
/// Plain integers (winnt.h values), so this stays testable off Windows.</summary>
public static class AclRights
{
    public const int WriteData = 0x2, AppendData = 0x4, WriteEa = 0x10, WriteAttributes = 0x100, Delete = 0x10000,
        WriteDac = 0x40000, WriteOwner = 0x80000, Synchronize = 0x100000;
    public const int FullControl = 0x1F01FF, Modify = 0x1301BF, ReadAndExecute = 0x1200A9;
    /// <summary>Rights that let someone change a file or folder.</summary>
    public const int Dangerous = WriteData | AppendData | Delete | WriteDac | WriteOwner | WriteAttributes | WriteEa;

    private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, GenericExecute = 0x20000000, GenericAll = 0x10000000;
    private const int FileGenericRead = 0x120089, FileGenericWrite = 0x120116, FileGenericExecute = 0x1200A0;

    public static int Effective(int raw)
    {
        uint u = unchecked((uint)raw);
        int specific = (int)(u & 0x0FFFFFFF);
        if ((u & GenericAll) != 0) specific |= FullControl;
        if ((u & GenericWrite) != 0) specific |= FileGenericWrite;
        if ((u & GenericRead) != 0) specific |= FileGenericRead;
        if ((u & GenericExecute) != 0) specific |= FileGenericExecute;
        return specific;
    }

    public static bool CanChange(int raw) => (Effective(raw) & Dangerous) != 0;

    public static string Describe(int raw)
    {
        var e = Effective(raw);
        if ((e & FullControl) == FullControl) return "모든 권한";
        if ((e & Modify) == Modify) return "수정";
        var parts = new List<string>();
        if ((e & (WriteData | AppendData)) != 0) parts.Add("쓰기");
        if ((e & Delete) != 0) parts.Add("삭제");
        if ((e & WriteDac) != 0) parts.Add("권한 변경");
        if ((e & WriteOwner) != 0) parts.Add("소유권 가져오기");
        if ((e & (WriteAttributes | WriteEa)) != 0) parts.Add("특성 쓰기");
        return parts.Count > 0 ? string.Join("·", parts) : $"0x{e:X}";
    }
}
