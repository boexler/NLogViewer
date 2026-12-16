using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace Sentinel.LogViewer.Helpers;

/// <summary>An app that Windows offers for a file</summary>
public sealed record ShellApp(string Name, ImageSource? Icon, Action Open);

/// <summary>
/// What the Windows shell does with a file: show it in the Explorer and open it with another app
/// </summary>
public static class ShellFiles
{
	public static void ShowInExplorer(string path) => Process.Start("explorer.exe", $"/select,\"{path}\"")?.Dispose();

	/// <summary>The apps that Windows recommends for the type of the file, as in "Open with" of the Explorer</summary>
	public static List<ShellApp> AppsFor(string path)
	{
		var apps = new List<ShellApp>();
		var extension = Path.GetExtension(path);
		if (extension.Length == 0)
			return apps;

		const int recommendedOnly = 1;
		Marshal.ThrowExceptionForHR(SHAssocEnumHandlers(extension, recommendedOnly, out var handlers));
		var next = new IAssocHandler[1];
		while (handlers.Next(1, next, out var fetched) == 0 && fetched == 1)
		{
			var handler = next[0];
			if (handler.GetUIName(out var name) == 0)
				apps.Add(new ShellApp(name, IconOf(handler), () => handler.Invoke(DataObjectOf(path))));
		}

		return apps;
	}

	/// <summary>The dialog of Windows to choose any app for the file</summary>
	public static void ChooseApp(string path, IntPtr owner)
	{
		const int allowRegistration = 0x1, exec = 0x4;
		const int cancelled = unchecked((int)0x800704C7);
		var info = new OpenAsInfo { File = path, Flags = allowRegistration | exec };
		var result = SHOpenWithDialog(owner, ref info);
		if (result != cancelled)
			Marshal.ThrowExceptionForHR(result);
	}

	private static ImageSource? IconOf(IAssocHandler handler)
	{
		if (handler.GetIconLocation(out var location, out var index) != 0 || string.IsNullOrEmpty(location))
			return null;

		try
		{
			// The icon of a Store app is a reference to a resource of its package, which stands for an image file.
			if (location.StartsWith('@'))
			{
				var file = new StringBuilder(1024);
				return SHLoadIndirectString(location, file, file.Capacity, IntPtr.Zero) == 0 ? new BitmapImage(new Uri(file.ToString())) : null;
			}

			var small = new IntPtr[1];
			if (ExtractIconEx(Environment.ExpandEnvironmentVariables(location), index, null, small, 1) == 0 || small[0] == IntPtr.Zero)
				return null;

			try
			{
				return Imaging.CreateBitmapSourceFromHIcon(small[0], Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
			}
			finally
			{
				DestroyIcon(small[0]);
			}
		}
		catch (Exception)
		{
			// An app whose icon cannot be read is listed without one.
			return null;
		}
	}

	private static IDataObject DataObjectOf(string path)
	{
		var shellItemId = typeof(IShellItem).GUID;
		SHCreateItemFromParsingName(path, IntPtr.Zero, ref shellItemId, out var item);
		var handlerId = new Guid("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4"); // BHID_DataObject
		var dataObjectId = typeof(IDataObject).GUID;
		return (IDataObject)item.BindToHandler(IntPtr.Zero, ref handlerId, ref dataObjectId);
	}

	// The methods of the interfaces are in the order of the Windows headers, which is what counts for COM.

	[ComImport, Guid("973810AE-9599-4B88-9E4D-6EE98C9552DA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface IEnumAssocHandlers
	{
		[PreserveSig]
		int Next(int count, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IAssocHandler[] handlers, out int fetched);
	}

	[ComImport, Guid("F04061AC-1659-4A3F-A954-775AA57FC083"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface IAssocHandler
	{
		[PreserveSig]
		int GetName([MarshalAs(UnmanagedType.LPWStr)] out string path);

		[PreserveSig]
		int GetUIName([MarshalAs(UnmanagedType.LPWStr)] out string name);

		[PreserveSig]
		int GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] out string path, out int index);

		[PreserveSig]
		int IsRecommended();

		[PreserveSig]
		int MakeDefault([MarshalAs(UnmanagedType.LPWStr)] string description);

		void Invoke(IDataObject data);
	}

	[ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
	private interface IShellItem
	{
		[return: MarshalAs(UnmanagedType.Interface)]
		object BindToHandler(IntPtr bindContext, [In] ref Guid handlerId, [In] ref Guid interfaceId);
	}

	[StructLayout(LayoutKind.Sequential)]
	private struct OpenAsInfo
	{
		[MarshalAs(UnmanagedType.LPWStr)] public string File;
		[MarshalAs(UnmanagedType.LPWStr)] public string? Class;
		public int Flags;
	}

	[DllImport("shell32.dll", CharSet = CharSet.Unicode)]
	private static extern int SHAssocEnumHandlers(string extension, int filter, out IEnumAssocHandlers handlers);

	[DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
	private static extern void SHCreateItemFromParsingName(string path, IntPtr bindContext, [In] ref Guid interfaceId, out IShellItem item);

	[DllImport("shell32.dll", CharSet = CharSet.Unicode)]
	private static extern int SHOpenWithDialog(IntPtr owner, ref OpenAsInfo info);

	[DllImport("shell32.dll", CharSet = CharSet.Unicode)]
	private static extern uint ExtractIconEx(string file, int index, IntPtr[]? large, IntPtr[] small, uint count);

	[DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
	private static extern int SHLoadIndirectString(string source, StringBuilder result, int length, IntPtr reserved);

	[DllImport("user32.dll")]
	private static extern bool DestroyIcon(IntPtr icon);
}
