using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Dalamud.Interface.ImGuiFileDialog;
using Dalamud.Utility;
using Dellow.Common;
using TerraFX.Interop.Windows;
using IServiceProvider = TerraFX.Interop.Windows.IServiceProvider;
using static TerraFX.Interop.Windows.Windows;

namespace Dellow.UI;

/// <summary>
/// Asks for files and folders with the window of Windows, which knows the places of the player and shows pictures and not only
/// their names. Where that does not work, the one of Dalamud is used. Can be called like that one.
/// </summary>
internal sealed class FileDialogs(Action<Action> runOnMainThread) : IDisposable
{
    private readonly FileDialogManager _fallback = new();
    // The one that is open, or was the last one. Only for the main thread.
    private Request? _last;
    private volatile bool _isDisposed;

    private sealed record Request(FileDialogOptions Options)
    {
        private volatile bool _isCancelled;

        public Thread? Thread { get; set; }

        public bool IsCancelled
            => _isCancelled;

        public void Cancel()
            => _isCancelled = true;
    }

    /// <summary> Shows the one of Dalamud if it is needed. </summary>
    public void Draw()
        => _fallback.Draw();

    /// <param name="filters"> Such as "Pictures{.png,.jpg},Poses{.pose}". </param>
    /// <param name="onClosed"> Called on the main thread in any case, with nothing if nothing was chosen. </param>
    /// <param name="maximumCount"> Zero for as many as wanted. </param>
    /// <param name="folder"> The folder to begin with, or null for the last one. </param>
    public void OpenFileDialog(string title, string filters, Action<bool, List<string>> onClosed, int maximumCount, string? folder = null)
        => Open(new FileDialogOptions(FileDialogKind.Open, title, FileDialogFilter.Parse(filters), folder) { IsMultiple = maximumCount != 1 }, onClosed,
            () => _fallback.OpenFileDialog(title, filters, onClosed, maximumCount, folder));

    /// <param name="extension"> The one of the filters that is chosen at first. </param>
    public void SaveFileDialog(string title, string filters, string name, string extension, Action<bool, string> onClosed, string? folder = null)
        => Open(new FileDialogOptions(FileDialogKind.Save, title, FileDialogFilter.Parse(filters), folder) { Name = name, Extension = extension },
            (isChosen, paths) => onClosed(isChosen, isChosen ? paths[0] : string.Empty),
            () => _fallback.SaveFileDialog(title, filters, name, extension, onClosed, folder));

    public void OpenFolderDialog(string title, Action<bool, string> onClosed, string? folder = null)
        => Open(new FileDialogOptions(FileDialogKind.Folder, title, [], folder),
            (isChosen, paths) => onClosed(isChosen, isChosen ? paths[0] : string.Empty), () => _fallback.OpenFolderDialog(title, onClosed, folder));

    private void Open(FileDialogOptions options, Action<bool, List<string>> onClosed, Action openFallback)
    {
        // The one of Wine is not better.
        if (Util.IsWine())
        {
            openFallback();
            return;
        }

        // Only one at a time, and the newest one is what someone wants.
        var previous = _last;
        previous?.Cancel();
        var request = _last = new Request(options);
        var owner = Svc.PluginInterface.UiBuilder.WindowHandlePtr;
        // The game goes on meanwhile.
        request.Thread = new Thread(() =>
        {
            previous?.Thread?.Join();
            List<string> paths = [];
            Exception? error = null;
            try
            {
                if (!_isDisposed)
                    paths = WindowsFileDialog.Show(owner, options, () => _isDisposed || request.IsCancelled);
            }
            catch (Exception ex)
            {
                error = ex;
            }

            if (_isDisposed)
                return;

            if (error == null)
            {
                runOnMainThread(() => onClosed(paths.Count > 0, paths));
                return;
            }

            PluginLog.Warning($"The window of Windows for '{options.Title}' did not work: {error}");
            runOnMainThread(openFallback);
        })
        {
            IsBackground = true,
            Name = "Dellow.FileDialog"
        };
        request.Thread.SetApartmentState(ApartmentState.STA);
        request.Thread.Start();
    }

    /// <summary> Closes the window if it is open. </summary>
    public void Dispose()
        => _isDisposed = true;
}

internal enum FileDialogKind
{
    Open,
    Save,
    Folder
}

/// <param name="Folder"> The folder to begin with, or null for the last one. </param>
internal sealed record FileDialogOptions(FileDialogKind Kind, string Title, IReadOnlyList<FileDialogFilter> Filters, string? Folder)
{
    private static readonly string[] PictureExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".webp"];

    public bool IsMultiple { get; init; }

    /// <summary> The name for a new file. </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary> The extension for a new file, with its dot. </summary>
    public string Extension { get; init; } = string.Empty;

    public bool ShowsPictures
        => Filters.Count > 0 && Filters.All(filter => filter.Extensions.All(extension => PictureExtensions.Contains(extension)));

    /// <summary> Windows remembers the last folder for each of these, so that poses do not begin in the folder of the pictures. </summary>
    public Guid GetId()
        => new(MD5.HashData(Encoding.UTF8.GetBytes(
            $"Dellow {Kind} {(ShowsPictures ? "pictures" : string.Join(',', Filters.SelectMany(filter => filter.Extensions)))}")));
}

/// <param name="Extensions"> With their dots. </param>
internal sealed record FileDialogFilter(string Name, string[] Extensions)
{
    /// <summary> Reads filters as Dalamud has them: "Pictures{.png,.jpg},Poses{.pose}", or only ".pose". </summary>
    public static FileDialogFilter[] Parse(string text)
    {
        var filters = new List<FileDialogFilter>();
        while (text.Length > 0)
        {
            var open = text.IndexOf('{');
            var close = text.IndexOf('}');
            if (open < 0 || close < open)
            {
                filters.AddRange(text.Split(',').Select(extension => new FileDialogFilter($"{extension.TrimStart('.').ToUpperInvariant()} files", [extension])));
                break;
            }

            filters.Add(new FileDialogFilter(text[..open], text[(open + 1)..close].Split(',', StringSplitOptions.TrimEntries)));
            text = text[(close + 1)..].TrimStart(',');
        }

        return [.. filters];
    }
}

/// <summary>
/// The window itself. Everything about COM is done by hand here, since .NET does not support it for code that can be unloaded,
/// such as plugins.
/// </summary>
internal static unsafe class WindowsFileDialog
{
    private const uint PictureSize = 128;
    private const uint TickMs = 100;
    // A folder needs a moment until it has its view, and then Windows sets the one that it remembers.
    private const int TicksForView = 5;
    private static readonly HRESULT Cancelled = unchecked((int)0x800704C7);

    private static readonly Guid FileOpenDialogId = new("dc1c5a9c-e88a-4dde-a5a1-60f82a20aef7");
    private static readonly Guid FileSaveDialogId = new("c0b4e2f3-ba21-4773-8dba-335ec946eb8b");
    private static readonly Guid PicturesFolderId = new("33e28130-4e1e-4676-835a-98395c3bc3bb");
    private static readonly Guid FolderViewServiceId = new("cde725b0-ccc9-4519-917e-325d72fab4ce");

    // A thread has at most one of these windows.
    [ThreadStatic]
    private static IFileDialog* _dialog;
    [ThreadStatic]
    private static Func<bool>? _isCancelled;
    [ThreadStatic]
    private static bool _showsPictures;
    [ThreadStatic]
    private static int _ticksLeft;

    /// <summary> Has to be called on a thread of its own. Returns when the window is closed. </summary>
    /// <returns> The paths of what was chosen, or nothing. </returns>
    public static List<string> Show(nint owner, FileDialogOptions options, Func<bool> isCancelled)
    {
        Marshal.ThrowExceptionForHR(CoInitializeEx(null, (uint)(COINIT.COINIT_APARTMENTTHREADED | COINIT.COINIT_DISABLE_OLE1DDE)));
        IFileDialog* dialog = null;
        void** events = null;
        uint cookie = 0;
        nuint timer = 0;
        try
        {
            var classId = options.Kind == FileDialogKind.Save ? FileSaveDialogId : FileOpenDialogId;
            Marshal.ThrowExceptionForHR(CoCreateInstance(&classId, null, (uint)CLSCTX.CLSCTX_INPROC_SERVER, __uuidof<IFileDialog>(), (void**)&dialog));
            var clientId = options.GetId();
            dialog->SetClientGuid(&clientId);
            uint flags;
            Marshal.ThrowExceptionForHR(dialog->GetOptions(&flags));
            // Without the second one, the game would look for its own files in the chosen folder.
            var added = FILEOPENDIALOGOPTIONS.FOS_FORCEFILESYSTEM | FILEOPENDIALOGOPTIONS.FOS_NOCHANGEDIR | FILEOPENDIALOGOPTIONS.FOS_DONTADDTORECENT;
            if (options.Kind == FileDialogKind.Folder)
                added |= FILEOPENDIALOGOPTIONS.FOS_PICKFOLDERS;
            if (options.Kind == FileDialogKind.Open)
                added |= FILEOPENDIALOGOPTIONS.FOS_FILEMUSTEXIST;
            if (options.IsMultiple)
                added |= FILEOPENDIALOGOPTIONS.FOS_ALLOWMULTISELECT;
            Marshal.ThrowExceptionForHR(dialog->SetOptions(flags | (uint)added));
            fixed (char* text = options.Title)
                dialog->SetTitle(text);
            SetFilters(dialog, options);
            SetFolders(dialog, options);
            events = CreateEvents();
            Marshal.ThrowExceptionForHR(dialog->Advise((IFileDialogEvents*)events, &cookie));
            _dialog = dialog;
            (_isCancelled, _ticksLeft) = (isCancelled, options.ShowsPictures ? TicksForView : 0);
            _showsPictures = options.ShowsPictures;
            timer = SetTimer(HWND.NULL, 0, TickMs, &OnTick);

            var result = dialog->Show((HWND)owner);
            if (result == Cancelled || isCancelled())
                return [];

            Marshal.ThrowExceptionForHR(result);
            return options.IsMultiple ? GetPaths(dialog) : [GetPath(dialog)];
        }
        finally
        {
            if (timer != 0)
                KillTimer(HWND.NULL, timer);
            _dialog = null;
            _isCancelled = null;
            if (dialog != null)
            {
                if (cookie != 0)
                    dialog->Unadvise(cookie);
                dialog->Release();
            }

            NativeMemory.Free(events);
            CoUninitialize();
        }
    }

    private static void SetFilters(IFileDialog* dialog, FileDialogOptions options)
    {
        if (options.Filters.Count > 0)
        {
            var filters = stackalloc COMDLG_FILTERSPEC[options.Filters.Count];
            var texts = new List<nint>();
            try
            {
                foreach (var (index, filter) in options.Filters.Index())
                {
                    texts.Add(Marshal.StringToHGlobalUni(filter.Name));
                    filters[index].pszName = (char*)texts[^1];
                    texts.Add(Marshal.StringToHGlobalUni(string.Join(';', filter.Extensions.Select(extension => $"*{extension}"))));
                    filters[index].pszSpec = (char*)texts[^1];
                }

                Marshal.ThrowExceptionForHR(dialog->SetFileTypes((uint)options.Filters.Count, filters));
            }
            finally
            {
                texts.ForEach(Marshal.FreeHGlobal);
            }
        }

        if (options.Kind != FileDialogKind.Save)
            return;

        // Counted from 1.
        var chosen = options.Filters.Index().FirstOrDefault(filter => filter.Item.Extensions.Contains(options.Extension)).Index;
        dialog->SetFileTypeIndex((uint)chosen + 1);
        // This also changes the extension when another filter is chosen.
        fixed (char* extension = options.Extension.TrimStart('.'), name = options.Name)
        {
            dialog->SetDefaultExtension(extension);
            dialog->SetFileName(name);
        }
    }

    private static void SetFolders(IFileDialog* dialog, FileDialogOptions options)
    {
        IShellItem* item = null;
        var pictures = PicturesFolderId;
        // Only for the first time. After that, it is the folder of the last picture.
        if (options.ShowsPictures && SHGetKnownFolderItem(&pictures, KNOWN_FOLDER_FLAG.KF_FLAG_DEFAULT, HANDLE.NULL, __uuidof<IShellItem>(), (void**)&item).SUCCEEDED)
        {
            dialog->SetDefaultFolder(item);
            item->Release();
        }

        if (options.Folder == null || !Directory.Exists(options.Folder))
            return;

        item = null;
        fixed (char* path = options.Folder)
            if (SHCreateItemFromParsingName(path, null, __uuidof<IShellItem>(), (void**)&item).FAILED)
                return;

        dialog->SetFolder(item);
        item->Release();
    }

    private static string GetPath(IFileDialog* dialog)
    {
        IShellItem* item = null;
        Marshal.ThrowExceptionForHR(dialog->GetResult(&item));
        try
        {
            return GetPath(item);
        }
        finally
        {
            item->Release();
        }
    }

    private static List<string> GetPaths(IFileDialog* dialog)
    {
        IFileOpenDialog* openDialog = null;
        Marshal.ThrowExceptionForHR(dialog->QueryInterface(__uuidof<IFileOpenDialog>(), (void**)&openDialog));
        IShellItemArray* items = null;
        var result = openDialog->GetResults(&items);
        openDialog->Release();
        Marshal.ThrowExceptionForHR(result);
        try
        {
            uint count;
            Marshal.ThrowExceptionForHR(items->GetCount(&count));
            var paths = new List<string>((int)count);
            for (uint i = 0; i < count; ++i)
            {
                IShellItem* item = null;
                Marshal.ThrowExceptionForHR(items->GetItemAt(i, &item));
                try
                {
                    paths.Add(GetPath(item));
                }
                finally
                {
                    item->Release();
                }
            }

            return paths;
        }
        finally
        {
            items->Release();
        }
    }

    private static string GetPath(IShellItem* item)
    {
        char* path = null;
        Marshal.ThrowExceptionForHR(item->GetDisplayName(SIGDN.SIGDN_FILESYSPATH, &path));
        try
        {
            return new string(path);
        }
        finally
        {
            CoTaskMemFree(path);
        }
    }

    /// <summary> Shows large pictures instead of a list of names. </summary>
    /// <returns> Whether the folder has a view already. </returns>
    private static bool TryShowPictures()
    {
        // This interface is as old as the window itself. Only the note that comes with it says that it is from Windows 11.
#pragma warning disable CA1416
        IServiceProvider* services = null;
        if (_dialog->QueryInterface(__uuidof<IServiceProvider>(), (void**)&services).FAILED)
            return false;

        IFolderView2* view = null;
        var serviceId = FolderViewServiceId;
        var result = services->QueryService(&serviceId, __uuidof<IFolderView2>(), (void**)&view);
        services->Release();
#pragma warning restore CA1416
        if (result.FAILED || view == null)
            return false;

        FOLDERVIEWMODE mode;
        int size;
        if (view->GetViewModeAndIconSize(&mode, &size).FAILED || size < PictureSize)
            view->SetViewModeAndIconSize(FOLDERVIEWMODE.FVM_THUMBNAIL, (int)PictureSize);
        view->Release();
        return true;
    }

    [UnmanagedCallersOnly]
    private static void OnTick(HWND window, uint message, nuint id, uint time)
    {
        if (_dialog == null)
            return;

        if (_isCancelled?.Invoke() == true)
            _dialog->Close(Cancelled);
        else if (_ticksLeft > 0 && TryShowPictures())
            --_ticksLeft;
    }

    /// <summary> An IFileDialogEvents that only cares for the folder. It is freed together with the window. </summary>
    private static void** CreateEvents()
    {
        const int methodCount = 10;
        // The object is only the pointer to its methods, which come right after it.
        var memory = (void**)NativeMemory.Alloc(methodCount + 1, (nuint)sizeof(void*));
        var methods = memory + 1;
        memory[0] = methods;
        methods[0] = (delegate* unmanaged<void*, Guid*, void**, int>)&QueryInterface;
        methods[1] = (delegate* unmanaged<void*, uint>)&KeepReference;
        methods[2] = (delegate* unmanaged<void*, uint>)&KeepReference;
        // OnFileOk, OnFolderChanging, OnFolderChange, OnSelectionChange
        methods[3] = (delegate* unmanaged<void*, void*, int>)&Ignore;
        methods[4] = (delegate* unmanaged<void*, void*, void*, int>)&IgnoreItem;
        methods[5] = (delegate* unmanaged<void*, void*, int>)&OnFolderChange;
        methods[6] = (delegate* unmanaged<void*, void*, int>)&Ignore;
        // OnShareViolation, OnTypeChange, OnOverwrite
        methods[7] = (delegate* unmanaged<void*, void*, void*, void*, int>)&UseDefault;
        methods[8] = (delegate* unmanaged<void*, void*, int>)&Ignore;
        methods[9] = (delegate* unmanaged<void*, void*, void*, void*, int>)&UseDefault;
        return memory;
    }

    [UnmanagedCallersOnly]
    private static int QueryInterface(void* self, Guid* id, void** result)
    {
        if (*id == __uuidof<IUnknown>() || *id == __uuidof<IFileDialogEvents>())
        {
            *result = self;
            return S.S_OK;
        }

        *result = null;
        return E.E_NOINTERFACE;
    }

    [UnmanagedCallersOnly]
    private static uint KeepReference(void* self)
        => 1;

    [UnmanagedCallersOnly]
    private static int Ignore(void* self, void* dialog)
        => S.S_OK;

    [UnmanagedCallersOnly]
    private static int IgnoreItem(void* self, void* dialog, void* item)
        => S.S_OK;

    [UnmanagedCallersOnly]
    private static int UseDefault(void* self, void* dialog, void* item, void* response)
        => E.E_NOTIMPL;

    [UnmanagedCallersOnly]
    private static int OnFolderChange(void* self, void* dialog)
    {
        _ticksLeft = _showsPictures ? TicksForView : 0;
        return S.S_OK;
    }
}
