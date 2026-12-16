using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Skydive.Windows;

/// <summary>Result of a second-approver check.</summary>
public sealed record ApproverResult(bool Ok, string? Name, string? Sid, string? Error);

/// <summary>
/// Dual control with a real Windows logon: the second approver types their own Windows credentials into the
/// system credential dialog (CredUI). The console checks them with <c>LogonUser</c> (network logon: no profile is
/// loaded, nothing is cached), optionally requires membership in an approver group, and refuses the operator's own
/// account. The password lives only in an unmanaged buffer that is zeroed right after the check; it is never
/// logged, stored or sent to the agent.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ApproverAuth
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDUI_INFO
    {
        public int cbSize;
        public IntPtr hwndParent;
        public string pszMessageText;
        public string pszCaptionText;
        public IntPtr hbmBanner;
    }

    private const int CREDUIWIN_GENERIC = 0x1, CREDUIWIN_CHECKBOX = 0x2;
    private const int ERROR_CANCELLED = 1223;
    private const int LOGON32_LOGON_NETWORK = 3, LOGON32_PROVIDER_DEFAULT = 0;

    [DllImport("credui.dll", CharSet = CharSet.Unicode)]
    private static extern int CredUIPromptForWindowsCredentials(ref CREDUI_INFO info, int authError, ref uint authPackage,
        IntPtr inAuthBuffer, uint inAuthBufferSize, out IntPtr outAuthBuffer, out uint outAuthBufferSize,
        [MarshalAs(UnmanagedType.Bool)] ref bool save, int flags);

    [DllImport("credui.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CredUnPackAuthenticationBuffer(int flags, IntPtr authBuffer, uint authBufferSize,
        StringBuilder userName, ref int maxUserName, StringBuilder domainName, ref int maxDomainName, IntPtr password, ref int maxPassword);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LogonUser(string user, string? domain, IntPtr password, int logonType, int provider, out IntPtr token);

    [DllImport("kernel32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(IntPtr h);
    [DllImport("ole32.dll")] private static extern void CoTaskMemFree(IntPtr p);

    /// <summary>Shows the dialog on its own STA thread and checks the credentials. <paramref name="group"/>: a
    /// Windows group the approver must belong to (e.g. <c>BANK\VCF-Approvers</c>); empty = any account.</summary>
    public static Task<ApproverResult> PromptAsync(IntPtr owner, string caption, string message, string group)
    {
        var tcs = new TaskCompletionSource<ApproverResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var t = new Thread(() =>
        {
            try { tcs.TrySetResult(Prompt(owner, caption, message, group)); }
            catch (Exception ex) { tcs.TrySetResult(new ApproverResult(false, null, null, ex.Message)); }
        }) { IsBackground = true, Name = "skydive-approver" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        return tcs.Task;
    }

    private static ApproverResult Prompt(IntPtr owner, string caption, string message, string group)
    {
        var info = new CREDUI_INFO { cbSize = Marshal.SizeOf<CREDUI_INFO>(), hwndParent = owner, pszCaptionText = caption, pszMessageText = message };
        uint package = 0;
        bool save = false;
        int rc = CredUIPromptForWindowsCredentials(ref info, 0, ref package, IntPtr.Zero, 0, out var buf, out var bufSize, ref save, CREDUIWIN_GENERIC);
        if (rc == ERROR_CANCELLED) return new ApproverResult(false, null, null, "2차 승인자가 인증을 취소했습니다");
        if (rc != 0) return new ApproverResult(false, null, null, $"자격 증명 창 오류 {rc}");
        const int maxPw = 512;
        var pw = Marshal.AllocHGlobal(maxPw * 2);
        try
        {
            var user = new StringBuilder(514);
            var domain = new StringBuilder(338);
            int u = user.Capacity, d = domain.Capacity, p = maxPw;
            if (!CredUnPackAuthenticationBuffer(0, buf, bufSize, user, ref u, domain, ref d, pw, ref p))
                return new ApproverResult(false, null, null, $"자격 증명을 읽지 못했습니다 ({Marshal.GetLastWin32Error()})");
            var name = user.ToString();
            string? dom = domain.Length > 0 ? domain.ToString() : null;
            if (dom == null && name.Contains('\\'))
            {
                dom = name[..name.IndexOf('\\')];
                name = name[(name.IndexOf('\\') + 1)..];
            }
            if (dom == ".") dom = Environment.MachineName;
            if (!LogonUser(name, dom, pw, LOGON32_LOGON_NETWORK, LOGON32_PROVIDER_DEFAULT, out var token))
                return new ApproverResult(false, null, null, "2차 승인자 인증 실패 (계정 또는 암호 확인)");
            try
            {
                using var id = new WindowsIdentity(token);
                var me = WindowsIdentity.GetCurrent().User;
                if (id.User != null && id.User == me) return new ApproverResult(false, id.Name, id.User.Value, "2차 승인자는 작업자 본인과 달라야 합니다");
                if (!string.IsNullOrWhiteSpace(group) && !new WindowsPrincipal(id).IsInRole(group))
                    return new ApproverResult(false, id.Name, id.User?.Value, $"{id.Name}은(는) 승인 그룹 {group}에 속하지 않습니다");
                return new ApproverResult(true, id.Name, id.User?.Value, null);
            }
            finally { CloseHandle(token); }
        }
        finally
        {
            for (int i = 0; i < maxPw * 2; i++) Marshal.WriteByte(pw, i, 0);
            Marshal.FreeHGlobal(pw);
            if (buf != IntPtr.Zero)
            {
                for (int i = 0; i < bufSize; i++) Marshal.WriteByte(buf, i, 0);
                CoTaskMemFree(buf);
            }
        }
    }
}

/// <summary>Checks that the managed config cannot be changed by ordinary users (it decides the LLM endpoint,
/// the allowlists and the approval rules).</summary>
[SupportedOSPlatform("windows")]
public static class ConfigFileAcl
{
    private static readonly SecurityIdentifier[] Ordinary =
    {
        new(WellKnownSidType.BuiltinUsersSid, null), new(WellKnownSidType.AuthenticatedUserSid, null),
        new(WellKnownSidType.WorldSid, null), new(WellKnownSidType.InteractiveSid, null),
    };

    private const FileSystemRights Dangerous = FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.Delete
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes;

    /// <summary>Principals other than administrators/SYSTEM that may change the file or its folder.</summary>
    public static List<string> WritableBy(string path)
    {
        var problems = new List<string>();
        var me = WindowsIdentity.GetCurrent();
        bool iAmAdmin = new WindowsPrincipal(me).IsInRole(WindowsBuiltInRole.Administrator);
        void Check(FileSystemSecurity sec, string what)
        {
            foreach (FileSystemAccessRule r in sec.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (r.AccessControlType != AccessControlType.Allow || (r.FileSystemRights & Dangerous) == 0) continue;
                var sid = (SecurityIdentifier)r.IdentityReference;
                bool ordinary = Ordinary.Contains(sid) || (!iAmAdmin && sid == me.User);
                if (!ordinary) continue;
                string name;
                try { name = sid.Translate(typeof(NTAccount)).Value; } catch (IdentityNotMappedException) { name = sid.Value; }
                problems.Add($"{what}: {name} ({r.FileSystemRights})");
            }
        }
        Check(new FileInfo(path).GetAccessControl(), "파일");
        if (Path.GetDirectoryName(path) is { } dir) Check(new DirectoryInfo(dir).GetAccessControl(), "폴더");
        return problems;
    }
}
