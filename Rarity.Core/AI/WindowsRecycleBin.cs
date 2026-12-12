using System.Runtime.InteropServices;

namespace Rarity.Core.AI;

internal static class WindowsRecycleBin
{
    internal static Task MoveAsync(string path, Action validate)
    {
        if (!OperatingSystem.IsWindows() || new DriveInfo(Path.GetPathRoot(path)!).DriveType != DriveType.Fixed)
            throw new IOException("Для этого диска корзина недоступна.");
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                Recycle(path, validate);
                done.TrySetResult();
            }
            catch (OperationCanceledException ex) { done.TrySetCanceled(ex.CancellationToken); }
            catch (Exception ex) { done.TrySetException(new IOException("Перенос в корзину не подтверждён.", ex)); }
        }) { IsBackground = true };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return done.Task;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void Recycle(string path, Action validate)
    {
        validate();
        var type = Type.GetTypeFromCLSID(new Guid("3AD05575-8857-4850-9277-11B85BDB8E09"), true)!;
        var operation = (IFileOperation)Activator.CreateInstance(type)!;
        nint item = 0;
        try
        {
            var iid = new Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE");
            SHCreateItemFromParsingName(path, 0, ref iid, out item);
            var sink = new RecycleCheck(validate);
            // RECYCLEONDELETE | EARLYFAILURE | NOERRORUI | SILENT | NOCONFIRMATION.
            // PreDeleteItem vetoes any fallback to permanent deletion.
            operation.SetOperationFlags(0x00080000 | 0x00100000 | 0x400 | 4 | 0x10);
            operation.DeleteItem(item, sink);
            operation.PerformOperations();
            operation.GetAnyOperationsAborted(out var aborted);
            if (aborted || !sink.Recycled) throw new IOException("Корзина недоступна.");
        }
        finally
        {
            if (item != 0) Marshal.Release(item);
            Marshal.FinalReleaseComObject(operation);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, nint context, ref Guid iid, out nint item);

    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(); void Unadvise(); void SetOperationFlags(uint flags);
        void SetProgressMessage(); void SetProgressDialog(); void SetProperties(); void SetOwnerWindow();
        void ApplyPropertiesToItem(); void ApplyPropertiesToItems(); void RenameItem(); void RenameItems();
        void MoveItem(); void MoveItems(); void CopyItem(); void CopyItems();
        void DeleteItem(nint item, [MarshalAs(UnmanagedType.Interface)] IProgressSink sink);
        void DeleteItems(); void NewItem(); void PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IProgressSink
    {
        void StartOperations();
        void FinishOperations(int result);
        void PreRenameItem(uint flags, nint item, nint name);
        void PostRenameItem(uint flags, nint item, nint name, int result, nint created);
        void PreMoveItem(uint flags, nint item, nint destination, nint name);
        void PostMoveItem(uint flags, nint item, nint destination, nint name, int result, nint created);
        void PreCopyItem(uint flags, nint item, nint destination, nint name);
        void PostCopyItem(uint flags, nint item, nint destination, nint name, int result, nint created);
        [PreserveSig] int PreDeleteItem(uint flags, nint item);
        void PostDeleteItem(uint flags, nint item, int result, nint created);
        void PreNewItem(uint flags, nint destination, nint name);
        void PostNewItem(uint flags, nint destination, nint name, nint template, uint attributes, int result, nint created);
        void UpdateProgress(uint total, uint done);
        void ResetTimer(); void PauseTimer(); void ResumeTimer();
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class RecycleCheck(Action validate) : IProgressSink
    {
        public bool Recycled { get; private set; }
        public int PreDeleteItem(uint flags, nint item)
        {
            const int abort = unchecked((int)0x80004004);
            if ((flags & 0x80) == 0) return abort;
            try { validate(); return 0; }
            catch { return abort; }
        }
        public void PostDeleteItem(uint flags, nint item, int result, nint created) =>
            Recycled = result >= 0 && (flags & 0x80) != 0 && created != 0;
        public void StartOperations() { }
        public void FinishOperations(int result) { }
        public void PreRenameItem(uint flags, nint item, nint name) { }
        public void PostRenameItem(uint flags, nint item, nint name, int result, nint created) { }
        public void PreMoveItem(uint flags, nint item, nint destination, nint name) { }
        public void PostMoveItem(uint flags, nint item, nint destination, nint name, int result, nint created) { }
        public void PreCopyItem(uint flags, nint item, nint destination, nint name) { }
        public void PostCopyItem(uint flags, nint item, nint destination, nint name, int result, nint created) { }
        public void PreNewItem(uint flags, nint destination, nint name) { }
        public void PostNewItem(uint flags, nint destination, nint name, nint template, uint attributes, int result, nint created) { }
        public void UpdateProgress(uint total, uint done) { }
        public void ResetTimer() { }
        public void PauseTimer() { }
        public void ResumeTimer() { }
    }
}
