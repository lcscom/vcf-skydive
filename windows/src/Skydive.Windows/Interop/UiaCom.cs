using System.Runtime.InteropServices;
using System.Runtime.Versioning;

// UI Automation client over COM (UIAutomationCore.dll), declared by hand instead of through the
// Interop.UIAutomationClient package so the console builds offline. Method order follows the vtables in
// UIAutomationClient.idl exactly (cross-checked against Wine's include/uiautomationclient.idl); slots this
// host never calls are declared as Unused* placeholders and must stay in place.
#pragma warning disable IDE1006, CA1712
namespace Skydive.Windows.Interop;

[StructLayout(LayoutKind.Sequential)]
public struct POINT
{
    public int X, Y;
    public POINT(int x, int y) { X = x; Y = y; }
}

public static class UiaIds
{
    // TreeScope
    public const int TreeScope_Element = 0x1, TreeScope_Children = 0x2, TreeScope_Descendants = 0x4, TreeScope_Subtree = 0x7;
    public const int AutomationElementMode_None = 0, AutomationElementMode_Full = 1;

    // Patterns
    public const int Invoke = 10000, Value = 10002, ExpandCollapse = 10005, SelectionItem = 10010, Toggle = 10015,
        ScrollItem = 10017, LegacyIAccessible = 10018;

    // Properties
    public const int RuntimeId = 30000, BoundingRectangle = 30001, ProcessId = 30002, ControlType = 30003,
        LocalizedControlType = 30004, Name = 30005, HasKeyboardFocus = 30008, IsKeyboardFocusable = 30009,
        IsEnabled = 30010, AutomationId = 30011, ClassName = 30012, HelpText = 30013, IsPassword = 30019,
        NativeWindowHandle = 30020, IsOffscreen = 30022, FrameworkId = 30024,
        IsExpandCollapsePatternAvailable = 30028, IsInvokePatternAvailable = 30031,
        IsSelectionItemPatternAvailable = 30036, IsTogglePatternAvailable = 30041, IsValuePatternAvailable = 30043,
        ValueValue = 30045, ValueIsReadOnly = 30046, ExpandCollapseState = 30070, SelectionItemIsSelected = 30079,
        ToggleState = 30086;

    // Control types
    public const int Button = 50000, Calendar = 50001, CheckBox = 50002, ComboBox = 50003, Edit = 50004, Hyperlink = 50005,
        Image = 50006, ListItem = 50007, List = 50008, Menu = 50009, MenuBar = 50010, MenuItem = 50011, ProgressBar = 50012,
        RadioButton = 50013, ScrollBar = 50014, Slider = 50015, Spinner = 50016, StatusBar = 50017, Tab = 50018,
        TabItem = 50019, Text = 50020, ToolBar = 50021, ToolTip = 50022, Tree = 50023, TreeItem = 50024, Custom = 50025,
        Group = 50026, Thumb = 50027, DataGrid = 50028, DataItem = 50029, Document = 50030, SplitButton = 50031,
        Window = 50032, Pane = 50033, Header = 50034, HeaderItem = 50035, Table = 50036, TitleBar = 50037,
        Separator = 50038, SemanticZoom = 50039, AppBar = 50040;
}

[ComImport, Guid("ff48dba4-60ef-4201-aa87-54103eef594e"), ClassInterface(ClassInterfaceType.None)]
public class CUIAutomation { }

[ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationCondition { }

[ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomation
{
    int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2);                       // 1
    void UnusedCompareRuntimeIds();                                                                 // 2
    IUIAutomationElement GetRootElement();                                                          // 3
    IUIAutomationElement ElementFromHandle(IntPtr hwnd);                                            // 4
    IUIAutomationElement ElementFromPoint(POINT pt);                                                // 5
    IUIAutomationElement GetFocusedElement();                                                       // 6
    void UnusedGetRootElementBuildCache();                                                          // 7
    IUIAutomationElement ElementFromHandleBuildCache(IntPtr hwnd, IUIAutomationCacheRequest cacheRequest); // 8
    void UnusedElementFromPointBuildCache();                                                        // 9
    IUIAutomationElement GetFocusedElementBuildCache(IUIAutomationCacheRequest cacheRequest);       // 10
    void UnusedCreateTreeWalker();                                                                  // 11
    IUIAutomationTreeWalker get_ControlViewWalker();                                                // 12
    void UnusedContentViewWalker();                                                                 // 13
    IUIAutomationTreeWalker get_RawViewWalker();                                                    // 14
    IUIAutomationCondition get_RawViewCondition();                                                  // 15
    IUIAutomationCondition get_ControlViewCondition();                                              // 16
    void UnusedContentViewCondition();                                                              // 17
    IUIAutomationCacheRequest CreateCacheRequest();                                                 // 18
    IUIAutomationCondition CreateTrueCondition();                                                   // 19
}

[ComImport, Guid("b32a92b5-bc25-4078-9c08-d7ee95c48e03"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationCacheRequest
{
    void AddProperty(int propertyId);                       // 1
    void AddPattern(int patternId);                         // 2
    void UnusedClone();                                     // 3
    int get_TreeScope();                                    // 4
    void put_TreeScope(int scope);                          // 5
    void UnusedGetTreeFilter();                             // 6
    void put_TreeFilter(IUIAutomationCondition filter);     // 7
    int get_AutomationElementMode();                        // 8
    void put_AutomationElementMode(int mode);               // 9
}

[ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationElement
{
    void SetFocus();                                                                                        // 1
    [return: MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[] GetRuntimeId();   // 2
    void UnusedFindFirst();                                                                                 // 3
    IUIAutomationElementArray FindAll(int scope, IUIAutomationCondition condition);                         // 4
    void UnusedFindFirstBuildCache();                                                                       // 5
    IUIAutomationElementArray FindAllBuildCache(int scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest); // 6
    IUIAutomationElement BuildUpdatedCache(IUIAutomationCacheRequest cacheRequest);                         // 7
    [return: MarshalAs(UnmanagedType.Struct)] object GetCurrentPropertyValue(int propertyId);               // 8
    void UnusedGetCurrentPropertyValueEx();                                                                 // 9
    [return: MarshalAs(UnmanagedType.Struct)] object GetCachedPropertyValue(int propertyId);                // 10
    void UnusedGetCachedPropertyValueEx();                                                                  // 11
    void UnusedGetCurrentPatternAs();                                                                       // 12
    void UnusedGetCachedPatternAs();                                                                        // 13
    [return: MarshalAs(UnmanagedType.IUnknown)] object GetCurrentPattern(int patternId);                    // 14
    void UnusedGetCachedPattern();                                                                          // 15
    IUIAutomationElement GetCachedParent();                                                                 // 16
    IUIAutomationElementArray GetCachedChildren();                                                          // 17
}

[ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationElementArray
{
    int get_Length();                               // 1
    IUIAutomationElement GetElement(int index);     // 2
}

[ComImport, Guid("4042c624-389c-4afc-a630-9df854a541fc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationTreeWalker
{
    IUIAutomationElement GetParentElement(IUIAutomationElement element);    // 1
    IUIAutomationElement? GetFirstChildElement(IUIAutomationElement element); // 2
}

[ComImport, Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationInvokePattern
{
    void Invoke();
}

[ComImport, Guid("a94cd8b1-0844-4cd6-9d2d-640537ab39e9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationValuePattern
{
    void SetValue([MarshalAs(UnmanagedType.BStr)] string val);
}

[ComImport, Guid("94cf8058-9b8d-4ab9-8bfd-4cd0a33c8c70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationTogglePattern
{
    void Toggle();
}

[ComImport, Guid("a8efa66a-0fda-421a-9194-38021f3578ea"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationSelectionItemPattern
{
    void Select();
}

[ComImport, Guid("619be086-1f4e-4ee4-bafa-210128738730"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationExpandCollapsePattern
{
    void Expand();
    void Collapse();
    int get_CurrentExpandCollapseState();
}

[ComImport, Guid("b488300f-d015-4f19-9c29-bb595e3645ef"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationScrollItemPattern
{
    void ScrollIntoView();
}

[ComImport, Guid("828055ad-355b-4435-86d5-3b51c14a9b1b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IUIAutomationLegacyIAccessiblePattern
{
    void Select(int flagsSelect);
    void DoDefaultAction();
}

/// <summary>Typed reads of UIA VARIANT property values; anything unexpected (including the
/// "not supported" sentinel object) reads as the default.</summary>
public static class UiaValues
{
    public static string Str(object? v) => v as string ?? "";
    public static bool Bool(object? v) => v is bool b && b;
    public static bool? BoolOpt(object? v) => v is bool b ? b : null;
    public static int Int(object? v) => v switch { int i => i, short s => s, long l => (int)l, _ => 0 };
    public static int[]? Ints(object? v) => v as int[];
    public static double[]? Rect(object? v) => v is double[] { Length: 4 } r ? r : null;
    public static IntPtr Hwnd(object? v) => v switch { int i => (IntPtr)i, long l => (IntPtr)l, _ => IntPtr.Zero };

    [SupportedOSPlatform("windows")]
    public static object? Cached(IUIAutomationElement el, int prop)
    {
        try { return el.GetCachedPropertyValue(prop); } catch (COMException) { return null; }
    }

    [SupportedOSPlatform("windows")]
    public static object? Current(IUIAutomationElement el, int prop)
    {
        try { return el.GetCurrentPropertyValue(prop); } catch (COMException) { return null; }
    }

    public static string RuntimeKey(int[]? id) => id == null ? "" : string.Join(".", id);
}
