using System.Runtime.InteropServices;

namespace Nothing.ComputerUse;

/// <summary>
/// Zero-bloat native COM interop for UIAutomationCore.dll (CUIAutomation8 / IUIAutomation2..6).
/// Verified directly against Windows SDK 10.0.26100.0 UIAutomationClient.h.
/// </summary>
internal static class Uia3
{
    public static readonly Guid ClsidCUIAutomation8 = new("e22ad333-b25f-460c-83d0-0581107395c9");
    public static readonly Guid IidIUIAutomation = new("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");
    public static readonly Guid IidIUIAutomation2 = new("34723aff-0c9d-49d0-9896-7ab52df8cd8a");
    public static readonly Guid IidIUIAutomation6 = new("aae072da-29e3-413d-87a7-192dbf81ed10");

    // Pattern IDs
    public const int UIA_InvokePatternId = 10000;
    public const int UIA_ValuePatternId = 10002;
    public const int UIA_ScrollPatternId = 10004;
    public const int UIA_ExpandCollapsePatternId = 10005;
    public const int UIA_SelectionItemPatternId = 10010;
    public const int UIA_TextPatternId = 10014;
    public const int UIA_TogglePatternId = 10015;
    public const int UIA_ScrollItemPatternId = 10017;

    // Event IDs
    public const int UIA_Window_WindowOpenedEventId = 20016;
    public const int UIA_Window_WindowClosedEventId = 20017;

    // Property IDs
    public const int UIA_RuntimeIdPropertyId = 30000;
    public const int UIA_BoundingRectanglePropertyId = 30001;
    public const int UIA_ControlTypePropertyId = 30003;
    public const int UIA_NamePropertyId = 30005;
    public const int UIA_HasKeyboardFocusPropertyId = 30008;
    public const int UIA_IsEnabledPropertyId = 30010;
    public const int UIA_AutomationIdPropertyId = 30011;
    public const int UIA_ClassNamePropertyId = 30012;
    public const int UIA_IsControlElementPropertyId = 30016;
    public const int UIA_IsPasswordPropertyId = 30019;
    public const int UIA_NativeWindowHandlePropertyId = 30020;
    public const int UIA_IsOffscreenPropertyId = 30022;
    public const int UIA_IsExpandCollapsePatternAvailablePropertyId = 30028;
    public const int UIA_IsInvokePatternAvailablePropertyId = 30031;
    public const int UIA_IsScrollPatternAvailablePropertyId = 30034;
    public const int UIA_IsSelectionItemPatternAvailablePropertyId = 30036;
    public const int UIA_IsTextPatternAvailablePropertyId = 30040;
    public const int UIA_IsTogglePatternAvailablePropertyId = 30041;
    public const int UIA_IsValuePatternAvailablePropertyId = 30043;
    public const int UIA_ValueValuePropertyId = 30045;
    public const int UIA_ValueIsReadOnlyPropertyId = 30046;
    public const int UIA_ScrollHorizontallyScrollablePropertyId = 30057;
    public const int UIA_ScrollVerticallyScrollablePropertyId = 30058;
    public const int UIA_ExpandCollapseExpandCollapseStatePropertyId = 30070;
    public const int UIA_SelectionItemIsSelectedPropertyId = 30079;
    public const int UIA_ToggleToggleStatePropertyId = 30086;
    public const int UIA_LandmarkTypePropertyId = 30157;
    public const int UIA_IsDialogPropertyId = 30174;

    // Control Type IDs
    public const int UIA_ButtonControlTypeId = 50000;
    public const int UIA_CheckBoxControlTypeId = 50002;
    public const int UIA_ComboBoxControlTypeId = 50003;
    public const int UIA_EditControlTypeId = 50004;
    public const int UIA_HyperlinkControlTypeId = 50005;
    public const int UIA_ListItemControlTypeId = 50007;
    public const int UIA_ListControlTypeId = 50008;
    public const int UIA_MenuControlTypeId = 50009;
    public const int UIA_MenuBarControlTypeId = 50010;
    public const int UIA_MenuItemControlTypeId = 50011;
    public const int UIA_RadioButtonControlTypeId = 50013;
    public const int UIA_ScrollBarControlTypeId = 50014;
    public const int UIA_SliderControlTypeId = 50015;
    public const int UIA_SpinnerControlTypeId = 50016;
    public const int UIA_StatusBarControlTypeId = 50017;
    public const int UIA_TabControlTypeId = 50018;
    public const int UIA_TabItemControlTypeId = 50019;
    public const int UIA_TextControlTypeId = 50020;
    public const int UIA_ToolBarControlTypeId = 50021;
    public const int UIA_TreeControlTypeId = 50023;
    public const int UIA_TreeItemControlTypeId = 50024;
    public const int UIA_CustomControlTypeId = 50025;
    public const int UIA_GroupControlTypeId = 50026;
    public const int UIA_DataGridControlTypeId = 50028;
    public const int UIA_DataItemControlTypeId = 50029;
    public const int UIA_DocumentControlTypeId = 50030;
    public const int UIA_SplitButtonControlTypeId = 50031;
    public const int UIA_WindowControlTypeId = 50032;
    public const int UIA_PaneControlTypeId = 50033;
    public const int UIA_TableControlTypeId = 50036;

    // Landmark Type IDs
    public const int UIA_CustomLandmarkTypeId = 80000;
    public const int UIA_FormLandmarkTypeId = 80001;
    public const int UIA_MainLandmarkTypeId = 80002;
    public const int UIA_NavigationLandmarkTypeId = 80003;
    public const int UIA_SearchLandmarkTypeId = 80004;

    public const uint CLSCTX_INPROC_SERVER = 0x1;
    public const int COINIT_MULTITHREADED = 0x0;
    public const uint WM_GETOBJECT = 0x003D;
    public const uint SMTO_ABORTIFHUNG = 0x0002;
    public const nint UiaRootObjectId = -25;
    public const nint ObjIdClient = -4;

    public static string ControlTypeToRole(int controlTypeId) => controlTypeId switch
    {
        UIA_ButtonControlTypeId => "button",
        UIA_CheckBoxControlTypeId => "checkbox",
        UIA_ComboBoxControlTypeId => "combobox",
        UIA_EditControlTypeId => "edit",
        UIA_HyperlinkControlTypeId => "hyperlink",
        UIA_ListItemControlTypeId => "listitem",
        UIA_ListControlTypeId => "list",
        UIA_MenuControlTypeId => "menu",
        UIA_MenuBarControlTypeId => "menubar",
        UIA_MenuItemControlTypeId => "menuitem",
        UIA_RadioButtonControlTypeId => "radiobutton",
        UIA_ScrollBarControlTypeId => "scrollbar",
        UIA_SliderControlTypeId => "slider",
        UIA_SpinnerControlTypeId => "spinner",
        UIA_StatusBarControlTypeId => "statusbar",
        UIA_TabControlTypeId => "tab",
        UIA_TabItemControlTypeId => "tabitem",
        UIA_TextControlTypeId => "text",
        UIA_ToolBarControlTypeId => "toolbar",
        UIA_TreeControlTypeId => "tree",
        UIA_TreeItemControlTypeId => "treeitem",
        UIA_CustomControlTypeId => "custom",
        UIA_GroupControlTypeId => "group",
        UIA_DataGridControlTypeId => "datagrid",
        UIA_DataItemControlTypeId => "dataitem",
        UIA_DocumentControlTypeId => "document",
        UIA_SplitButtonControlTypeId => "splitbutton",
        UIA_WindowControlTypeId => "window",
        UIA_PaneControlTypeId => "pane",
        UIA_TableControlTypeId => "table",
        _ => "control",
    };

    public static string? LandmarkToLabel(int landmarkId) => landmarkId switch
    {
        UIA_FormLandmarkTypeId => "form",
        UIA_MainLandmarkTypeId => "main",
        UIA_NavigationLandmarkTypeId => "nav",
        UIA_SearchLandmarkTypeId => "search",
        _ => null,
    };

    public static IUIAutomation? CreateAutomation(out bool coalesced)
    {
        coalesced = false;
        Guid clsid = ClsidCUIAutomation8;
        Guid iid = IidIUIAutomation;
        int hr = CoCreateInstance(ref clsid, 0, CLSCTX_INPROC_SERVER, ref iid, out object? obj);
        if (hr < 0 || obj is not IUIAutomation auto)
            return null;

        if (auto is IUIAutomation2 auto2)
        {
            try
            {
                auto2.put_AutoSetFocus(0);
                auto2.put_ConnectionTimeout(250);
                auto2.put_TransactionTimeout(500);
            }
            catch { }
        }

        // Best-effort IUIAutomation6 event coalescing + connection recovery via raw vtable slots
        // (avoids duplicating 60+ inherited method signatures).
        nint unk = Marshal.GetIUnknownForObject(auto);
        try
        {
            Guid iid6 = IidIUIAutomation6;
            if (Marshal.QueryInterface(unk, in iid6, out nint p6) == 0 && p6 != 0)
            {
                try
                {
                    // IUIAutomation6 vtable counts:
                    // IUnknown(3) + IUIAutomation(55) + IUIAutomation2(6) + IUIAutomation3(2)
                    // + IUIAutomation4(2) + IUIAutomation5(2) = 70 base slots.
                    // IUIAutomation6: [70] CreateEventHandlerGroup, [71] Add, [72] Remove,
                    // [73] get_ConnectionRecoveryBehavior, [74] put_ConnectionRecoveryBehavior,
                    // [75] get_CoalesceEvents, [76] put_CoalesceEvents.
                    nint vtbl = Marshal.ReadIntPtr(p6);
                    var putRecovery = Marshal.GetDelegateForFunctionPointer<PutIntDelegate>(Marshal.ReadIntPtr(vtbl, 74 * nint.Size));
                    var putCoalesce = Marshal.GetDelegateForFunctionPointer<PutIntDelegate>(Marshal.ReadIntPtr(vtbl, 76 * nint.Size));
                    putRecovery(p6, 1 /* ConnectionRecoveryBehaviorOptions_Enabled */);
                    coalesced = putCoalesce(p6, 1 /* CoalesceEventsOptions_Enabled */) >= 0;
                }
                catch { }
                finally { Marshal.Release(p6); }
            }
        }
        finally { Marshal.Release(unk); }

        return auto;
    }

    /// <summary>
    /// Wakes Chromium / Electron / WebView2 / WhatsApp accessibility providers via WM_GETOBJECT
    /// without requiring --remote-debugging-port. Fast, bounded by SMTO_ABORTIFHUNG (120 ms).
    /// </summary>
    public static bool TriggerChromiumAccessibility(nint rootHwnd)
    {
        if (rootHwnd == 0) return false;
        bool nudged = false;
        try
        {
            SendMessageTimeout(rootHwnd, WM_GETOBJECT, 0, UiaRootObjectId, SMTO_ABORTIFHUNG, 120, out _);
            EnumChildWindows(rootHwnd, (child, _) =>
            {
                Span<char> buf = stackalloc char[64];
                int len = GetClassName(child, ref buf[0], buf.Length);
                if (len <= 0) return true;
                ReadOnlySpan<char> cls = buf[..len];
                if (cls.StartsWith("Chrome_RenderWidgetHostHWND", StringComparison.Ordinal) ||
                    cls.StartsWith("Intermediate D3D Window", StringComparison.Ordinal) ||
                    cls.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal) ||
                    cls.Contains("WebView", StringComparison.OrdinalIgnoreCase))
                {
                    SendMessageTimeout(child, WM_GETOBJECT, 0, UiaRootObjectId, SMTO_ABORTIFHUNG, 120, out _);
                    SendMessageTimeout(child, WM_GETOBJECT, 0, ObjIdClient, SMTO_ABORTIFHUNG, 80, out _);
                    nudged = true;
                }
                return true;
            }, 0);
        }
        catch { }
        return nudged;
    }

    public static Uia3Variant IntVariant(int value) => new() { vt = 3 /* VT_I4 */, lVal = value };
    public static Uia3Variant BoolVariant(bool value) => new() { vt = 11 /* VT_BOOL */, iVal = value ? (short)-1 : (short)0 };
    public static Uia3Variant StringVariant(string value) => new() { vt = 8 /* VT_BSTR */, ptr = Marshal.StringToBSTR(value) };

    public static bool ReadCachedBool(IUIAutomationElement el, int propertyId)
    {
        if (el.GetCachedPropertyValueEx(propertyId, 0, out Uia3Variant v) < 0) return false;
        try { return v.vt == 11 /* VT_BOOL */ && v.iVal != 0; }
        finally { VariantClear(ref v); }
    }

    public static int ReadCachedInt(IUIAutomationElement el, int propertyId, int fallback = 0)
    {
        if (el.GetCachedPropertyValueEx(propertyId, 0, out Uia3Variant v) < 0) return fallback;
        try
        {
            return v.vt switch
            {
                3 /* VT_I4 */ => v.lVal,
                2 /* VT_I2 */ => v.iVal,
                20 /* VT_I8 */ => unchecked((int)v.ptr),
                _ => fallback,
            };
        }
        finally { VariantClear(ref v); }
    }

    public static string ReadCachedString(IUIAutomationElement el, int propertyId)
    {
        if (el.GetCachedPropertyValueEx(propertyId, 0, out Uia3Variant v) < 0) return "";
        try { return v.vt == 8 /* VT_BSTR */ && v.ptr != 0 ? Marshal.PtrToStringBSTR(v.ptr) : ""; }
        finally { VariantClear(ref v); }
    }

    public static int[]? ReadCachedIntArray(IUIAutomationElement el, int propertyId)
    {
        if (el.GetCachedPropertyValueEx(propertyId, 0, out Uia3Variant v) < 0) return null;
        try
        {
            if (v.vt != (0x2000 | 3) /* VT_ARRAY | VT_I4 */ || v.ptr == 0) return null;
            return ReadSafeArrayInt(v.ptr);
        }
        finally { VariantClear(ref v); }
    }

    public static int[]? ReadSafeArrayInt(nint psa)
    {
        if (psa == 0) return null;
        if (SafeArrayGetLBound(psa, 1, out int lb) < 0 || SafeArrayGetUBound(psa, 1, out int ub) < 0)
            return null;
        int count = ub - lb + 1;
        if (count <= 0 || count > 64) return null;
        if (SafeArrayAccessData(psa, out nint data) < 0) return null;
        try
        {
            var result = new int[count];
            Marshal.Copy(data, result, 0, count);
            return result;
        }
        finally { SafeArrayUnaccessData(psa); }
    }

    public static ScreenRect ReadCachedRect(IUIAutomationElement el)
    {
        if (el.get_CachedBoundingRectangle(out TAGRECT r) < 0) return ScreenRect.Empty;
        int w = r.right - r.left;
        int h = r.bottom - r.top;
        if (w <= 0 || h <= 0) return ScreenRect.Empty;
        return new ScreenRect(r.left, r.top, w, h);
    }

    public static ScreenRect ReadCurrentRect(IUIAutomationElement el)
    {
        if (el.get_CurrentBoundingRectangle(out TAGRECT r) < 0) return ScreenRect.Empty;
        int w = r.right - r.left;
        int h = r.bottom - r.top;
        if (w <= 0 || h <= 0) return ScreenRect.Empty;
        return new ScreenRect(r.left, r.top, w, h);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PutIntDelegate(nint thisPtr, int value);

    private delegate bool EnumChildProc(nint hwnd, nint lParam);

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(ref Guid rclsid, nint pUnkOuter, uint dwClsContext, ref Guid riid,
        [MarshalAs(UnmanagedType.IUnknown)] out object? ppv);

    [DllImport("ole32.dll")]
    public static extern int CoInitializeEx(nint pvReserved, int dwCoInit);

    [DllImport("ole32.dll")]
    public static extern void CoUninitialize();

    [DllImport("oleaut32.dll")]
    public static extern int VariantClear(ref Uia3Variant pvarg);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetLBound(nint psa, uint nDim, out int plLbound);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayGetUBound(nint psa, uint nDim, out int plUbound);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayAccessData(nint psa, out nint ppvData);

    [DllImport("oleaut32.dll")]
    private static extern int SafeArrayUnaccessData(nint psa);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint hWnd, uint msg, nint wParam, nint lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(nint hWndParent, EnumChildProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hWnd, ref char lpClassName, int nMaxCount);
}

[StructLayout(LayoutKind.Sequential)]
internal struct TAGRECT
{
    public int left, top, right, bottom;
}

[StructLayout(LayoutKind.Sequential)]
internal struct TAGPOINT
{
    public int x, y;
}

[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct Uia3Variant
{
    [FieldOffset(0)] public ushort vt;
    [FieldOffset(2)] public ushort wReserved1;
    [FieldOffset(4)] public ushort wReserved2;
    [FieldOffset(6)] public ushort wReserved3;
    [FieldOffset(8)] public short iVal;
    [FieldOffset(8)] public int lVal;
    [FieldOffset(8)] public double dblVal;
    [FieldOffset(8)] public nint ptr;
}

internal enum Uia3TreeScope
{
    None = 0,
    Element = 1,
    Children = 2,
    Descendants = 4,
    Parent = 8,
    Ancestors = 16,
    Subtree = 7,
}

internal enum Uia3AutomationElementMode
{
    None = 0,
    Full = 1,
}

internal enum Uia3ToggleState
{
    Off = 0,
    On = 1,
    Indeterminate = 2,
}

internal enum Uia3ExpandCollapseState
{
    Collapsed = 0,
    Expanded = 1,
    PartiallyExpanded = 2,
    LeafNode = 3,
}

internal enum Uia3ScrollAmount
{
    LargeDecrement = 0,
    SmallDecrement = 1,
    NoAmount = 2,
    LargeIncrement = 3,
    SmallIncrement = 4,
}

internal enum Uia3StructureChangeType
{
    ChildAdded = 0,
    ChildRemoved = 1,
    ChildrenInvalidated = 2,
    ChildrenBulkAdded = 3,
    ChildrenBulkRemoved = 4,
    ChildrenReordered = 5,
}

[ComImport, Guid("352ffba8-0973-437c-a61f-f64cafd81df9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationCondition { }

[ComImport, Guid("14314595-b4bc-4055-95f2-58f2e42c9855"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationElementArray
{
    [PreserveSig] int get_Length(out int length);
    [PreserveSig] int GetElement(int index, out IUIAutomationElement? element);
}

[ComImport, Guid("b32a92b5-bc25-4078-9c08-d7ee95c48e03"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationCacheRequest
{
    [PreserveSig] int AddProperty(int propertyId);
    [PreserveSig] int AddPattern(int patternId);
    [PreserveSig] int Clone(out IUIAutomationCacheRequest? clonedRequest);
    [PreserveSig] int get_TreeScope(out Uia3TreeScope scope);
    [PreserveSig] int put_TreeScope(Uia3TreeScope scope);
    [PreserveSig] int get_TreeFilter(out IUIAutomationCondition? filter);
    [PreserveSig] int put_TreeFilter(IUIAutomationCondition filter);
    [PreserveSig] int get_AutomationElementMode(out Uia3AutomationElementMode mode);
    [PreserveSig] int put_AutomationElementMode(Uia3AutomationElementMode mode);
}

[ComImport, Guid("c270f6b5-5c69-4290-9745-7a7f97169468"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationFocusChangedEventHandler
{
    [PreserveSig] int HandleFocusChangedEvent(IUIAutomationElement? sender);
}

[ComImport, Guid("e81d1b4e-11c5-42f8-9754-e7036c79f054"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationStructureChangedEventHandler
{
    [PreserveSig] int HandleStructureChangedEvent(IUIAutomationElement? sender, Uia3StructureChangeType changeType,
        [MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] int[]? runtimeId);
}

[ComImport, Guid("146c3c17-f12e-4e22-8c27-f894b9b79c69"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationEventHandler
{
    [PreserveSig] int HandleAutomationEvent(IUIAutomationElement? sender, int eventId);
}

[ComImport, Guid("fb377fbe-8ea6-46d5-9c73-6499642d3059"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationInvokePattern
{
    [PreserveSig] int Invoke();
}

[ComImport, Guid("a94cd8b1-0844-4cd6-9d2d-640537ab39e9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationValuePattern
{
    [PreserveSig] int SetValue([MarshalAs(UnmanagedType.BStr)] string val);
    [PreserveSig] int get_CurrentValue([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CurrentIsReadOnly(out int retVal);
    [PreserveSig] int get_CachedValue([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CachedIsReadOnly(out int retVal);
}

[ComImport, Guid("94cf8058-9b8d-4ab9-8bfd-4cd0a33c8c70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTogglePattern
{
    [PreserveSig] int Toggle();
    [PreserveSig] int get_CurrentToggleState(out Uia3ToggleState retVal);
    [PreserveSig] int get_CachedToggleState(out Uia3ToggleState retVal);
}

[ComImport, Guid("a8efa66a-0fda-421a-9194-38021f3578ea"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationSelectionItemPattern
{
    [PreserveSig] int Select();
    [PreserveSig] int AddToSelection();
    [PreserveSig] int RemoveFromSelection();
    [PreserveSig] int get_CurrentIsSelected(out int retVal);
    [PreserveSig] int get_CurrentSelectionContainer(out IUIAutomationElement? retVal);
    [PreserveSig] int get_CachedIsSelected(out int retVal);
    [PreserveSig] int get_CachedSelectionContainer(out IUIAutomationElement? retVal);
}

[ComImport, Guid("619be086-1f4e-4ee4-bafa-210128738730"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationExpandCollapsePattern
{
    [PreserveSig] int Expand();
    [PreserveSig] int Collapse();
    [PreserveSig] int get_CurrentExpandCollapseState(out Uia3ExpandCollapseState retVal);
    [PreserveSig] int get_CachedExpandCollapseState(out Uia3ExpandCollapseState retVal);
}

[ComImport, Guid("88f4d42a-e881-459d-a77c-73bbbb7e02dc"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationScrollPattern
{
    [PreserveSig] int Scroll(Uia3ScrollAmount horizontalAmount, Uia3ScrollAmount verticalAmount);
    [PreserveSig] int SetScrollPercent(double horizontalPercent, double verticalPercent);
    [PreserveSig] int get_CurrentHorizontalScrollPercent(out double retVal);
    [PreserveSig] int get_CurrentVerticalScrollPercent(out double retVal);
    [PreserveSig] int get_CurrentHorizontalViewSize(out double retVal);
    [PreserveSig] int get_CurrentVerticalViewSize(out double retVal);
    [PreserveSig] int get_CurrentHorizontallyScrollable(out int retVal);
    [PreserveSig] int get_CurrentVerticallyScrollable(out int retVal);
    [PreserveSig] int get_CachedHorizontalScrollPercent(out double retVal);
    [PreserveSig] int get_CachedVerticalScrollPercent(out double retVal);
    [PreserveSig] int get_CachedHorizontalViewSize(out double retVal);
    [PreserveSig] int get_CachedVerticalViewSize(out double retVal);
    [PreserveSig] int get_CachedHorizontallyScrollable(out int retVal);
    [PreserveSig] int get_CachedVerticallyScrollable(out int retVal);
}

[ComImport, Guid("a543cc6a-f4ae-494b-8239-c814481187a8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTextRange
{
    [PreserveSig] int Clone(out IUIAutomationTextRange? clonedRange);
    [PreserveSig] int Compare(IUIAutomationTextRange range, out int areSame);
    [PreserveSig] int CompareEndpoints(int srcEndPoint, IUIAutomationTextRange range, int targetEndPoint, out int compValue);
    [PreserveSig] int ExpandToEnclosingUnit(int textUnit);
    [PreserveSig] int FindAttribute(int attr, Uia3Variant val, int backward, out IUIAutomationTextRange? found);
    [PreserveSig] int FindText([MarshalAs(UnmanagedType.BStr)] string text, int backward, int ignoreCase, out IUIAutomationTextRange? found);
    [PreserveSig] int GetAttributeValue(int attr, out Uia3Variant value);
    [PreserveSig] int GetBoundingRectangles(out nint rectangles);
    [PreserveSig] int GetEnclosingElement(out IUIAutomationElement? enclosingElement);
    [PreserveSig] int GetText(int maxLength, [MarshalAs(UnmanagedType.BStr)] out string text);
    [PreserveSig] int Move(int unit, int count, out int moved);
    [PreserveSig] int MoveEndpointByUnit(int endpoint, int unit, int count, out int moved);
    [PreserveSig] int MoveEndpointByRange(int srcEndPoint, IUIAutomationTextRange range, int targetEndPoint);
    [PreserveSig] int Select();
    [PreserveSig] int AddToSelection();
    [PreserveSig] int RemoveFromSelection();
    [PreserveSig] int ScrollIntoView(int alignToTop);
    [PreserveSig] int GetChildren(out IUIAutomationElementArray? children);
}

[ComImport, Guid("b488300f-d015-4f19-9c29-bb595e3645ef"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationScrollItemPattern
{
    [PreserveSig] int ScrollIntoView();
}

[ComImport, Guid("32eba289-3583-42c9-9c59-3b6d9a1e9b6a"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationTextPattern
{
    [PreserveSig] int RangeFromPoint(TAGPOINT pt, out IUIAutomationTextRange? range);
    [PreserveSig] int RangeFromChild(IUIAutomationElement child, out IUIAutomationTextRange? range);
    [PreserveSig] int GetSelection(out IUIAutomationTextRange? ranges);
    [PreserveSig] int GetVisibleRanges(out nint ranges);
    [PreserveSig] int get_DocumentRange(out IUIAutomationTextRange? range);
    [PreserveSig] int get_SupportedTextSelection(out int supportedTextSelection);
}

[ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomationElement
{
    [PreserveSig] int SetFocus();
    [PreserveSig] int GetRuntimeId(out nint runtimeIdSafeArray);
    [PreserveSig] int FindFirst(Uia3TreeScope scope, IUIAutomationCondition condition, out IUIAutomationElement? found);
    [PreserveSig] int FindAll(Uia3TreeScope scope, IUIAutomationCondition condition, out IUIAutomationElementArray? found);
    [PreserveSig] int FindFirstBuildCache(Uia3TreeScope scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? found);
    [PreserveSig] int FindAllBuildCache(Uia3TreeScope scope, IUIAutomationCondition condition, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElementArray? found);
    [PreserveSig] int BuildUpdatedCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? updatedElement);
    [PreserveSig] int GetCurrentPropertyValue(int propertyId, out Uia3Variant retVal);
    [PreserveSig] int GetCurrentPropertyValueEx(int propertyId, int ignoreDefaultValue, out Uia3Variant retVal);
    [PreserveSig] int GetCachedPropertyValue(int propertyId, out Uia3Variant retVal);
    [PreserveSig] int GetCachedPropertyValueEx(int propertyId, int ignoreDefaultValue, out Uia3Variant retVal);
    [PreserveSig] int GetCurrentPatternAs(int patternId, ref Guid riid, out nint patternObject);
    [PreserveSig] int GetCachedPatternAs(int patternId, ref Guid riid, out nint patternObject);
    [PreserveSig] int GetCurrentPattern(int patternId, [MarshalAs(UnmanagedType.IUnknown)] out object? patternObject);
    [PreserveSig] int GetCachedPattern(int patternId, [MarshalAs(UnmanagedType.IUnknown)] out object? patternObject);
    [PreserveSig] int GetCachedParent(out IUIAutomationElement? parent);
    [PreserveSig] int GetCachedChildren(out IUIAutomationElementArray? children);
    [PreserveSig] int get_CurrentProcessId(out int retVal);
    [PreserveSig] int get_CurrentControlType(out int retVal);
    [PreserveSig] int get_CurrentLocalizedControlType([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CurrentName([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CurrentAcceleratorKey([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CurrentAccessKey([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CurrentHasKeyboardFocus(out int retVal);
    [PreserveSig] int get_CurrentIsKeyboardFocusable(out int retVal);
    [PreserveSig] int get_CurrentIsEnabled(out int retVal);
    [PreserveSig] int get_CurrentAutomationId([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CurrentClassName([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CurrentHelpText([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CurrentCulture(out int retVal);
    [PreserveSig] int get_CurrentIsControlElement(out int retVal);
    [PreserveSig] int get_CurrentIsContentElement(out int retVal);
    [PreserveSig] int get_CurrentIsPassword(out int retVal);
    [PreserveSig] int get_CurrentNativeWindowHandle(out nint retVal);
    [PreserveSig] int get_CurrentItemType([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CurrentIsOffscreen(out int retVal);
    [PreserveSig] int get_CurrentOrientation(out int retVal);
    [PreserveSig] int get_CurrentFrameworkId([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CurrentIsRequiredForForm(out int retVal);
    [PreserveSig] int get_CurrentItemStatus([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CurrentBoundingRectangle(out TAGRECT retVal);
    [PreserveSig] int get_CurrentLabeledBy(out IUIAutomationElement? retVal);
    [PreserveSig] int get_CurrentAriaRole([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CurrentAriaProperties([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CurrentIsDataValidForForm(out int retVal);
    [PreserveSig] int get_CurrentControllerFor(out IUIAutomationElementArray? retVal);
    [PreserveSig] int get_CurrentDescribedBy(out IUIAutomationElementArray? retVal);
    [PreserveSig] int get_CurrentFlowsTo(out IUIAutomationElementArray? retVal);
    [PreserveSig] int get_CurrentProviderDescription([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CachedProcessId(out int retVal);
    [PreserveSig] int get_CachedControlType(out int retVal);
    [PreserveSig] int get_CachedLocalizedControlType([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CachedName([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CachedAcceleratorKey([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CachedAccessKey([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CachedHasKeyboardFocus(out int retVal);
    [PreserveSig] int get_CachedIsKeyboardFocusable(out int retVal);
    [PreserveSig] int get_CachedIsEnabled(out int retVal);
    [PreserveSig] int get_CachedAutomationId([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CachedClassName([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CachedHelpText([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CachedCulture(out int retVal);
    [PreserveSig] int get_CachedIsControlElement(out int retVal);
    [PreserveSig] int get_CachedIsContentElement(out int retVal);
    [PreserveSig] int get_CachedIsPassword(out int retVal);
    [PreserveSig] int get_CachedNativeWindowHandle(out nint retVal);
    [PreserveSig] int get_CachedItemType([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CachedIsOffscreen(out int retVal);
    [PreserveSig] int get_CachedOrientation(out int retVal);
    [PreserveSig] int get_CachedFrameworkId([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CachedIsRequiredForForm(out int retVal);
    [PreserveSig] int get_CachedItemStatus([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CachedBoundingRectangle(out TAGRECT retVal);
    [PreserveSig] int get_CachedLabeledBy(out IUIAutomationElement? retVal);
    [PreserveSig] int get_CachedAriaRole([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CachedAriaProperties([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int get_CachedIsDataValidForForm(out int retVal);
    [PreserveSig] int get_CachedControllerFor(out IUIAutomationElementArray? retVal);
    [PreserveSig] int get_CachedDescribedBy(out IUIAutomationElementArray? retVal);
    [PreserveSig] int get_CachedFlowsTo(out IUIAutomationElementArray? retVal);
    [PreserveSig] int get_CachedProviderDescription([MarshalAs(UnmanagedType.BStr)] out string retVal);
    [PreserveSig] int GetClickablePoint(out TAGPOINT clickable, out int gotClickable);
}

[ComImport, Guid("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomation
{
    [PreserveSig] int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2, out int areSame);
    [PreserveSig] int CompareRuntimeIds(nint runtimeId1, nint runtimeId2, out int areSame);
    [PreserveSig] int GetRootElement(out IUIAutomationElement? root);
    [PreserveSig] int ElementFromHandle(nint hwnd, out IUIAutomationElement? element);
    [PreserveSig] int ElementFromPoint(TAGPOINT pt, out IUIAutomationElement? element);
    [PreserveSig] int GetFocusedElement(out IUIAutomationElement? element);
    [PreserveSig] int GetRootElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? root);
    [PreserveSig] int ElementFromHandleBuildCache(nint hwnd, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
    [PreserveSig] int ElementFromPointBuildCache(TAGPOINT pt, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
    [PreserveSig] int GetFocusedElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
    [PreserveSig] int CreateTreeWalker(IUIAutomationCondition pCondition, out nint walker);
    [PreserveSig] int get_ControlViewWalker(out nint walker);
    [PreserveSig] int get_ContentViewWalker(out nint walker);
    [PreserveSig] int get_RawViewWalker(out nint walker);
    [PreserveSig] int get_RawViewCondition(out IUIAutomationCondition? condition);
    [PreserveSig] int get_ControlViewCondition(out IUIAutomationCondition? condition);
    [PreserveSig] int get_ContentViewCondition(out IUIAutomationCondition? condition);
    [PreserveSig] int CreateCacheRequest(out IUIAutomationCacheRequest? cacheRequest);
    [PreserveSig] int CreateTrueCondition(out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateFalseCondition(out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreatePropertyCondition(int propertyId, Uia3Variant value, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreatePropertyConditionEx(int propertyId, Uia3Variant value, int flags, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateAndCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateAndConditionFromArray(nint conditions, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateAndConditionFromNativeArray([MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IUIAutomationCondition[] conditions, int conditionCount, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateOrCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateOrConditionFromArray(nint conditions, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateOrConditionFromNativeArray([MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IUIAutomationCondition[] conditions, int conditionCount, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateNotCondition(IUIAutomationCondition condition, out IUIAutomationCondition? newCondition);
    [PreserveSig] int AddAutomationEventHandler(int eventId, IUIAutomationElement element, Uia3TreeScope scope, IUIAutomationCacheRequest? cacheRequest, IUIAutomationEventHandler handler);
    [PreserveSig] int RemoveAutomationEventHandler(int eventId, IUIAutomationElement element, IUIAutomationEventHandler handler);
    [PreserveSig] int AddPropertyChangedEventHandlerNativeArray(IUIAutomationElement element, Uia3TreeScope scope, IUIAutomationCacheRequest? cacheRequest, nint handler, nint propertyArray, int propertyCount);
    [PreserveSig] int AddPropertyChangedEventHandler(IUIAutomationElement element, Uia3TreeScope scope, IUIAutomationCacheRequest? cacheRequest, nint handler, nint propertyArray);
    [PreserveSig] int RemovePropertyChangedEventHandler(IUIAutomationElement element, nint handler);
    [PreserveSig] int AddStructureChangedEventHandler(IUIAutomationElement element, Uia3TreeScope scope, IUIAutomationCacheRequest? cacheRequest, IUIAutomationStructureChangedEventHandler handler);
    [PreserveSig] int RemoveStructureChangedEventHandler(IUIAutomationElement element, IUIAutomationStructureChangedEventHandler handler);
    [PreserveSig] int AddFocusChangedEventHandler(IUIAutomationCacheRequest? cacheRequest, IUIAutomationFocusChangedEventHandler handler);
    [PreserveSig] int RemoveFocusChangedEventHandler(IUIAutomationFocusChangedEventHandler handler);
    [PreserveSig] int RemoveAllEventHandlers();
    [PreserveSig] int IntNativeArrayToSafeArray(nint array, int arrayCount, out nint safeArray);
    [PreserveSig] int IntSafeArrayToNativeArray(nint intArray, out nint array, out int arrayCount);
    [PreserveSig] int RectToVariant(TAGRECT rc, out Uia3Variant var);
    [PreserveSig] int VariantToRect(Uia3Variant var, out TAGRECT rc);
    [PreserveSig] int SafeArrayToRectNativeArray(nint rects, out nint rectArray, out int rectArrayCount);
    [PreserveSig] int CreateProxyFactoryEntry(nint factory, out nint factoryEntry);
    [PreserveSig] int get_ProxyFactoryMapping(out nint table);
    [PreserveSig] int GetPropertyProgrammaticName(int property, [MarshalAs(UnmanagedType.BStr)] out string name);
    [PreserveSig] int GetPatternProgrammaticName(int pattern, [MarshalAs(UnmanagedType.BStr)] out string name);
    [PreserveSig] int PollForPotentialSupportedPatterns(IUIAutomationElement pElement, out nint patternIds, out nint patternNames);
    [PreserveSig] int PollForPotentialSupportedProperties(IUIAutomationElement pElement, out nint propertyIds, out nint propertyNames);
    [PreserveSig] int CheckNotSupported(Uia3Variant value, out int isNotSupported);
    [PreserveSig] int get_ReservedNotSupportedValue([MarshalAs(UnmanagedType.IUnknown)] out object? notSupportedValue);
    [PreserveSig] int get_ReservedMixedAttributeValue([MarshalAs(UnmanagedType.IUnknown)] out object? mixedAttributeValue);
    [PreserveSig] int ElementFromIAccessible(nint accessible, int childId, out IUIAutomationElement? element);
    [PreserveSig] int ElementFromIAccessibleBuildCache(nint accessible, int childId, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
}

[ComImport, Guid("34723aff-0c9d-49d0-9896-7ab52df8cd8a"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IUIAutomation2
{
    // IUIAutomation slots [3..57]
    [PreserveSig] int CompareElements(IUIAutomationElement el1, IUIAutomationElement el2, out int areSame);
    [PreserveSig] int CompareRuntimeIds(nint runtimeId1, nint runtimeId2, out int areSame);
    [PreserveSig] int GetRootElement(out IUIAutomationElement? root);
    [PreserveSig] int ElementFromHandle(nint hwnd, out IUIAutomationElement? element);
    [PreserveSig] int ElementFromPoint(TAGPOINT pt, out IUIAutomationElement? element);
    [PreserveSig] int GetFocusedElement(out IUIAutomationElement? element);
    [PreserveSig] int GetRootElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? root);
    [PreserveSig] int ElementFromHandleBuildCache(nint hwnd, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
    [PreserveSig] int ElementFromPointBuildCache(TAGPOINT pt, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
    [PreserveSig] int GetFocusedElementBuildCache(IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
    [PreserveSig] int CreateTreeWalker(IUIAutomationCondition pCondition, out nint walker);
    [PreserveSig] int get_ControlViewWalker(out nint walker);
    [PreserveSig] int get_ContentViewWalker(out nint walker);
    [PreserveSig] int get_RawViewWalker(out nint walker);
    [PreserveSig] int get_RawViewCondition(out IUIAutomationCondition? condition);
    [PreserveSig] int get_ControlViewCondition(out IUIAutomationCondition? condition);
    [PreserveSig] int get_ContentViewCondition(out IUIAutomationCondition? condition);
    [PreserveSig] int CreateCacheRequest(out IUIAutomationCacheRequest? cacheRequest);
    [PreserveSig] int CreateTrueCondition(out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateFalseCondition(out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreatePropertyCondition(int propertyId, Uia3Variant value, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreatePropertyConditionEx(int propertyId, Uia3Variant value, int flags, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateAndCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateAndConditionFromArray(nint conditions, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateAndConditionFromNativeArray([MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IUIAutomationCondition[] conditions, int conditionCount, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateOrCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateOrConditionFromArray(nint conditions, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateOrConditionFromNativeArray([MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IUIAutomationCondition[] conditions, int conditionCount, out IUIAutomationCondition? newCondition);
    [PreserveSig] int CreateNotCondition(IUIAutomationCondition condition, out IUIAutomationCondition? newCondition);
    [PreserveSig] int AddAutomationEventHandler(int eventId, IUIAutomationElement element, Uia3TreeScope scope, IUIAutomationCacheRequest? cacheRequest, IUIAutomationEventHandler handler);
    [PreserveSig] int RemoveAutomationEventHandler(int eventId, IUIAutomationElement element, IUIAutomationEventHandler handler);
    [PreserveSig] int AddPropertyChangedEventHandlerNativeArray(IUIAutomationElement element, Uia3TreeScope scope, IUIAutomationCacheRequest? cacheRequest, nint handler, nint propertyArray, int propertyCount);
    [PreserveSig] int AddPropertyChangedEventHandler(IUIAutomationElement element, Uia3TreeScope scope, IUIAutomationCacheRequest? cacheRequest, nint handler, nint propertyArray);
    [PreserveSig] int RemovePropertyChangedEventHandler(IUIAutomationElement element, nint handler);
    [PreserveSig] int AddStructureChangedEventHandler(IUIAutomationElement element, Uia3TreeScope scope, IUIAutomationCacheRequest? cacheRequest, IUIAutomationStructureChangedEventHandler handler);
    [PreserveSig] int RemoveStructureChangedEventHandler(IUIAutomationElement element, IUIAutomationStructureChangedEventHandler handler);
    [PreserveSig] int AddFocusChangedEventHandler(IUIAutomationCacheRequest? cacheRequest, IUIAutomationFocusChangedEventHandler handler);
    [PreserveSig] int RemoveFocusChangedEventHandler(IUIAutomationFocusChangedEventHandler handler);
    [PreserveSig] int RemoveAllEventHandlers();
    [PreserveSig] int IntNativeArrayToSafeArray(nint array, int arrayCount, out nint safeArray);
    [PreserveSig] int IntSafeArrayToNativeArray(nint intArray, out nint array, out int arrayCount);
    [PreserveSig] int RectToVariant(TAGRECT rc, out Uia3Variant var);
    [PreserveSig] int VariantToRect(Uia3Variant var, out TAGRECT rc);
    [PreserveSig] int SafeArrayToRectNativeArray(nint rects, out nint rectArray, out int rectArrayCount);
    [PreserveSig] int CreateProxyFactoryEntry(nint factory, out nint factoryEntry);
    [PreserveSig] int get_ProxyFactoryMapping(out nint table);
    [PreserveSig] int GetPropertyProgrammaticName(int property, [MarshalAs(UnmanagedType.BStr)] out string name);
    [PreserveSig] int GetPatternProgrammaticName(int pattern, [MarshalAs(UnmanagedType.BStr)] out string name);
    [PreserveSig] int PollForPotentialSupportedPatterns(IUIAutomationElement pElement, out nint patternIds, out nint patternNames);
    [PreserveSig] int PollForPotentialSupportedProperties(IUIAutomationElement pElement, out nint propertyIds, out nint propertyNames);
    [PreserveSig] int CheckNotSupported(Uia3Variant value, out int isNotSupported);
    [PreserveSig] int get_ReservedNotSupportedValue([MarshalAs(UnmanagedType.IUnknown)] out object? notSupportedValue);
    [PreserveSig] int get_ReservedMixedAttributeValue([MarshalAs(UnmanagedType.IUnknown)] out object? mixedAttributeValue);
    [PreserveSig] int ElementFromIAccessible(nint accessible, int childId, out IUIAutomationElement? element);
    [PreserveSig] int ElementFromIAccessibleBuildCache(nint accessible, int childId, IUIAutomationCacheRequest cacheRequest, out IUIAutomationElement? element);
    // IUIAutomation2 slots [58..63]
    [PreserveSig] int get_AutoSetFocus(out int autoSetFocus);
    [PreserveSig] int put_AutoSetFocus(int autoSetFocus);
    [PreserveSig] int get_ConnectionTimeout(out uint timeout);
    [PreserveSig] int put_ConnectionTimeout(uint timeout);
    [PreserveSig] int get_TransactionTimeout(out uint timeout);
    [PreserveSig] int put_TransactionTimeout(uint timeout);
}
