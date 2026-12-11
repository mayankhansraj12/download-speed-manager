using System.Runtime.InteropServices;

namespace Dsm.Tools;

/// <summary>
/// UI Automation notification events (what AccessibleObject.RaiseAutomationNotification sends) with their text.
/// The managed System.Windows.Automation client has no handler for them, so this asks the COM client directly.
/// Only the methods used are declared by name; the rest keep the vtable order and must not be called.
/// </summary>
internal sealed class NotificationWatch : IDisposable
{
    private readonly IUIAutomation5 _automation;
    private readonly nint _element;
    private readonly Handler _handler;

    public NotificationWatch(nint hwnd, Action<string, string, string, string, string> onNotification)
    {
        _automation = (IUIAutomation5)new CUIAutomation8();
        Marshal.ThrowExceptionForHR(_automation.ElementFromHandle(hwnd, out _element));
        _handler = new Handler(onNotification);
        Marshal.ThrowExceptionForHR(_automation.AddNotificationEventHandler(_element, 7 /* TreeScope_Subtree */, 0, _handler));
    }

    public void Dispose()
    {
        try { _automation.RemoveNotificationEventHandler(_element, _handler); } catch { /* ending anyway */ }
        if (_element != 0) Marshal.Release(_element);
    }

    private sealed class Handler(Action<string, string, string, string, string> onNotification) : IUIAutomationNotificationEventHandler
    {
        private static readonly string[] Kinds = ["ItemAdded", "ItemRemoved", "ActionCompleted", "ActionAborted", "Other"];
        private static readonly string[] Processings = ["ImportantAll", "ImportantMostRecent", "All", "MostRecent", "CurrentThenMostRecent"];

        public int HandleNotificationEvent(nint sender, int kind, int processing, string displayString, string activityId)
        {
            var who = "?";
            try
            {
                if (sender != 0 && Marshal.GetObjectForIUnknown(sender) is IUIAutomationElement element && element.get_CurrentName(out var name) == 0) who = $"\"{name}\"";
            }
            catch { /* the name is only decoration */ }
            onNotification(kind is >= 0 and < 5 ? Kinds[kind] : kind.ToString(), processing is >= 0 and < 5 ? Processings[processing] : processing.ToString(),
                displayString, activityId, who);
            return 0;
        }
    }

    [ComImport, Guid("e22ad333-b25f-460c-83d0-0581107395c9")]
    private class CUIAutomation8;

    [ComImport, Guid("C7CB2637-E6C2-4D0C-85DE-4948C02175C7"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationNotificationEventHandler
    {
        [PreserveSig]
        int HandleNotificationEvent(nint sender, int notificationKind, int notificationProcessing,
            [MarshalAs(UnmanagedType.BStr)] string displayString, [MarshalAs(UnmanagedType.BStr)] string activityId);
    }

    [ComImport, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomationElement
    {
        void SetFocus_NotUsed(); void GetRuntimeId_NotUsed(); void FindFirst_NotUsed(); void FindAll_NotUsed(); void FindFirstBuildCache_NotUsed();
        void FindAllBuildCache_NotUsed(); void BuildUpdatedCache_NotUsed(); void GetCurrentPropertyValue_NotUsed(); void GetCurrentPropertyValueEx_NotUsed();
        void GetCachedPropertyValue_NotUsed(); void GetCachedPropertyValueEx_NotUsed(); void GetCurrentPatternAs_NotUsed(); void GetCachedPatternAs_NotUsed();
        void GetCurrentPattern_NotUsed(); void GetCachedPattern_NotUsed(); void GetCachedParent_NotUsed(); void GetCachedChildren_NotUsed();
        void get_CurrentProcessId_NotUsed(); void get_CurrentControlType_NotUsed(); void get_CurrentLocalizedControlType_NotUsed();

        [PreserveSig] int get_CurrentName([MarshalAs(UnmanagedType.BStr)] out string name);
    }

    /// <summary>IUIAutomation to IUIAutomation5 as one vtable: 3 IUnknown slots (supplied), then 67 methods.</summary>
    [ComImport, Guid("25F700C8-D816-4057-A9DC-3CBDEE77E256"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IUIAutomation5
    {
        // IUIAutomation (55 methods)
        void CompareElements_NotUsed(); void CompareRuntimeIds_NotUsed(); void GetRootElement_NotUsed();
        [PreserveSig] int ElementFromHandle(nint hwnd, out nint element);
        void ElementFromPoint_NotUsed(); void GetFocusedElement_NotUsed(); void GetRootElementBuildCache_NotUsed(); void ElementFromHandleBuildCache_NotUsed();
        void ElementFromPointBuildCache_NotUsed(); void GetFocusedElementBuildCache_NotUsed(); void CreateTreeWalker_NotUsed(); void get_ControlViewWalker_NotUsed();
        void get_ContentViewWalker_NotUsed(); void get_RawViewWalker_NotUsed(); void get_RawViewCondition_NotUsed(); void get_ControlViewCondition_NotUsed();
        void get_ContentViewCondition_NotUsed(); void CreateCacheRequest_NotUsed(); void CreateTrueCondition_NotUsed(); void CreateFalseCondition_NotUsed();
        void CreatePropertyCondition_NotUsed(); void CreatePropertyConditionEx_NotUsed(); void CreateAndCondition_NotUsed(); void CreateAndConditionFromArray_NotUsed();
        void CreateAndConditionFromNativeArray_NotUsed(); void CreateOrCondition_NotUsed(); void CreateOrConditionFromArray_NotUsed(); void CreateOrConditionFromNativeArray_NotUsed();
        void CreateNotCondition_NotUsed(); void AddAutomationEventHandler_NotUsed(); void RemoveAutomationEventHandler_NotUsed();
        void AddPropertyChangedEventHandlerNativeArray_NotUsed(); void AddPropertyChangedEventHandler_NotUsed(); void RemovePropertyChangedEventHandler_NotUsed();
        void AddStructureChangedEventHandler_NotUsed(); void RemoveStructureChangedEventHandler_NotUsed(); void AddFocusChangedEventHandler_NotUsed();
        void RemoveFocusChangedEventHandler_NotUsed(); void RemoveAllEventHandlers_NotUsed(); void IntNativeArrayToSafeArray_NotUsed(); void IntSafeArrayToNativeArray_NotUsed();
        void RectToVariant_NotUsed(); void VariantToRect_NotUsed(); void SafeArrayToRectNativeArray_NotUsed(); void CreateProxyFactoryEntry_NotUsed();
        void get_ProxyFactoryMapping_NotUsed(); void GetPropertyProgrammaticName_NotUsed(); void GetPatternProgrammaticName_NotUsed();
        void PollForPotentialSupportedPatterns_NotUsed(); void PollForPotentialSupportedProperties_NotUsed(); void CheckNotSupported_NotUsed();
        void get_ReservedNotSupportedValue_NotUsed(); void get_ReservedMixedAttributeValue_NotUsed(); void ElementFromIAccessible_NotUsed(); void ElementFromIAccessibleBuildCache_NotUsed();
        // IUIAutomation2 (6)
        void get_AutoSetFocus_NotUsed(); void put_AutoSetFocus_NotUsed(); void get_ConnectionTimeout_NotUsed(); void put_ConnectionTimeout_NotUsed();
        void get_TransactionTimeout_NotUsed(); void put_TransactionTimeout_NotUsed();
        // IUIAutomation3 (2)
        void AddTextEditTextChangedEventHandler_NotUsed(); void RemoveTextEditTextChangedEventHandler_NotUsed();
        // IUIAutomation4 (2)
        void AddChangesEventHandler_NotUsed(); void RemoveChangesEventHandler_NotUsed();
        // IUIAutomation5 (2)
        [PreserveSig] int AddNotificationEventHandler(nint element, int scope, nint cacheRequest, IUIAutomationNotificationEventHandler handler);
        [PreserveSig] int RemoveNotificationEventHandler(nint element, IUIAutomationNotificationEventHandler handler);
    }
}
