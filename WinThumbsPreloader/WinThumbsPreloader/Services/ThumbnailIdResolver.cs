#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace WinThumbsPreloader.Services
{
    /// <summary>
    /// Resolves Windows <c>System.ThumbnailCacheId</c> (<c>PKEY_ThumbnailCacheId</c>) 64-bit hashes
    /// using lightweight metadata-only Shell property store APIs (never hydrating cloud-only files).
    /// </summary>
    [SupportedOSPlatform("windows")]
    internal static class ThumbnailIdResolver
    {
        private const ushort VT_UI8 = 21;
        private const uint GPS_FASTPROPERTIESONLY = 0x8;
        private const uint GPS_DEFAULT = 0x0;

        // PKEY_ThumbnailCacheId = {446D16B1-8DAD-4870-A748-402EA43D788C}, pid = 100 (propkey.h)
        private static readonly PROPERTYKEY PkeyThumbnailCacheId = new()
        {
            fmtid = new Guid("446D16B1-8DAD-4870-A748-402EA43D788C"),
            pid = 100
        };

        private static readonly Guid IID_IShellItem = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
        private static readonly Guid IID_IShellItem2 = new("7e9fb0d3-919f-4307-ab2e-9b1860310c93");
        private static readonly Guid IID_IPropertyStore = new("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99");
        private static readonly Guid BHID_PropertyStore = new("0384e1a4-1523-439c-a4c8-ab911052f586");

        /// <summary>
        /// Reads <c>PKEY_ThumbnailCacheId</c> from a file or directory path without opening file streams.
        /// Uses <c>GPS_FASTPROPERTIESONLY</c> first and falls back to <c>GPS_DEFAULT</c> only when allowed.
        /// </summary>
        public static bool TryGetThumbnailCacheId(string fullPath, out ulong cacheId, bool allowSlowFallback = true)
        {
            cacheId = 0;
            if (string.IsNullOrWhiteSpace(fullPath))
                return false;

            if (TryGetFromParsingName(fullPath, GPS_FASTPROPERTIESONLY, out cacheId))
                return true;

            if (!allowSlowFallback)
                return false;

            return TryGetFromParsingName(fullPath, GPS_DEFAULT, out cacheId);
        }

        /// <summary>
        /// Reads <c>PKEY_ThumbnailCacheId</c> from an existing <see cref="ThumbnailPreloader.IShellItem"/>.
        /// </summary>
        public static bool TryGetThumbnailCacheId(ThumbnailPreloader.IShellItem shellItem, out ulong cacheId)
        {
            cacheId = 0;
            if (shellItem == null)
                return false;

            IntPtr storePtr = IntPtr.Zero;
            IPropertyStore? store = null;
            try
            {
                shellItem.BindToHandler(IntPtr.Zero, BHID_PropertyStore, IID_IPropertyStore, out storePtr);
                if (storePtr == IntPtr.Zero)
                    return false;

                store = (IPropertyStore)Marshal.GetObjectForIUnknown(storePtr);
                return TryReadThumbnailCacheId(store, out cacheId);
            }
            catch
            {
                return false;
            }
            finally
            {
                if (store != null && Marshal.IsComObject(store))
                {
                    try { Marshal.ReleaseComObject(store); } catch { }
                }
                if (storePtr != IntPtr.Zero)
                {
                    Marshal.Release(storePtr);
                }
            }
        }

        /// <summary>
        /// Extracts the 64-bit little-endian cache ID from a 16-byte <c>WTS_THUMBNAILID</c> buffer.
        /// </summary>
        public static ulong ExtractCacheIdFromWtsThumbnailId(ReadOnlySpan<byte> rgbKey16)
        {
            if (rgbKey16.Length < 8)
                return 0;

            return BitConverter.ToUInt64(rgbKey16.Slice(0, 8));
        }

        private static bool TryGetFromParsingName(string fullPath, uint flags, out ulong cacheId)
        {
            cacheId = 0;
            Guid iid = IID_IPropertyStore;
            IntPtr storePtr = IntPtr.Zero;
            IPropertyStore? store = null;

            try
            {
                int hr = SHGetPropertyStoreFromParsingName(fullPath, IntPtr.Zero, flags, ref iid, out storePtr);
                if (hr < 0 || storePtr == IntPtr.Zero)
                    return false;

                store = (IPropertyStore)Marshal.GetObjectForIUnknown(storePtr);
                return TryReadThumbnailCacheId(store, out cacheId);
            }
            catch
            {
                return false;
            }
            finally
            {
                if (store != null && Marshal.IsComObject(store))
                {
                    try { Marshal.ReleaseComObject(store); } catch { }
                }
                if (storePtr != IntPtr.Zero)
                {
                    Marshal.Release(storePtr);
                }
            }
        }

        private static bool TryReadThumbnailCacheId(IPropertyStore store, out ulong cacheId)
        {
            cacheId = 0;
            PROPVARIANT pv = default;
            try
            {
                PROPERTYKEY key = PkeyThumbnailCacheId;
                int hr = store.GetValue(ref key, out pv);
                if (hr >= 0 && pv.vt == VT_UI8 && pv.uhVal != 0)
                {
                    cacheId = pv.uhVal;
                    return true;
                }
                return false;
            }
            finally
            {
                PropVariantClear(ref pv);
            }
        }

        /// <summary>
        /// STA-thread-affine fast <c>PKEY_ThumbnailCacheId</c> resolver that caches parent directory
        /// <c>IShellItem</c> pointers and binds children via <c>SHCreateItemFromRelativeName</c> +
        /// <c>IShellItem2.GetUInt64</c>, never invoking slow stream-opening <c>GPS_DEFAULT</c> fallbacks.
        /// </summary>
        internal sealed class ShellIdSession : IDisposable
        {
            private const int MaxCachedParents = 128;
            private readonly Dictionary<string, IntPtr> _parentCache = new(StringComparer.OrdinalIgnoreCase);
            private readonly Queue<string> _parentInsertionOrder = new();
            private bool _disposed;

            public ShellIdSession()
            {
                if (System.Threading.Thread.CurrentThread.GetApartmentState() != System.Threading.ApartmentState.STA)
                {
                    throw new InvalidOperationException("ShellIdSession must be constructed on an STA thread.");
                }
            }

            public bool TryGetThumbnailCacheIdFast(
                string fullPath,
                string? parentDirectory,
                string? relativeName,
                out ulong cacheId)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cacheId = 0;

                if (string.IsNullOrWhiteSpace(fullPath))
                    return false;

                if (!string.IsNullOrEmpty(parentDirectory) && !string.IsNullOrEmpty(relativeName))
                {
                    IntPtr parentPtr = GetOrCreateParentShellItem(parentDirectory);
                    if (parentPtr != IntPtr.Zero &&
                        TryGetFromRelativeShellItem2(parentPtr, relativeName, out cacheId))
                    {
                        return true;
                    }
                }

                if (TryGetFromParsingShellItem2(fullPath, out cacheId))
                    return true;

                return TryGetFromParsingName(fullPath, GPS_FASTPROPERTIESONLY, out cacheId);
            }

            private IntPtr GetOrCreateParentShellItem(string parentDirectory)
            {
                if (_parentCache.TryGetValue(parentDirectory, out IntPtr cached))
                    return cached;

                Guid iidParent = IID_IShellItem;
                int hr = SHCreateItemFromParsingName(parentDirectory, IntPtr.Zero, ref iidParent, out IntPtr created);
                if (hr < 0 || created == IntPtr.Zero)
                    return IntPtr.Zero;

                while (_parentCache.Count >= MaxCachedParents && _parentInsertionOrder.Count > 0)
                {
                    string oldestKey = _parentInsertionOrder.Dequeue();
                    if (_parentCache.Remove(oldestKey, out IntPtr oldestPtr) && oldestPtr != IntPtr.Zero)
                    {
                        try { Marshal.Release(oldestPtr); } catch { }
                    }
                }

                _parentCache[parentDirectory] = created;
                _parentInsertionOrder.Enqueue(parentDirectory);
                return created;
            }

            private static bool TryGetFromRelativeShellItem2(IntPtr parentPtr, string relativeName, out ulong cacheId)
            {
                cacheId = 0;
                Guid iid2 = IID_IShellItem2;
                IntPtr childPtr = IntPtr.Zero;
                IShellItem2? item2 = null;

                try
                {
                    int hr = SHCreateItemFromRelativeName(parentPtr, relativeName, IntPtr.Zero, ref iid2, out childPtr);
                    if (hr < 0 || childPtr == IntPtr.Zero)
                        return false;

                    item2 = (IShellItem2)Marshal.GetObjectForIUnknown(childPtr);
                    PROPERTYKEY key = PkeyThumbnailCacheId;
                    hr = item2.GetUInt64(ref key, out ulong val);
                    if (hr >= 0 && val != 0)
                    {
                        cacheId = val;
                        return true;
                    }
                    return false;
                }
                catch
                {
                    return false;
                }
                finally
                {
                    if (item2 != null && Marshal.IsComObject(item2))
                    {
                        try { Marshal.ReleaseComObject(item2); } catch { }
                    }
                    if (childPtr != IntPtr.Zero)
                    {
                        Marshal.Release(childPtr);
                    }
                }
            }

            private static bool TryGetFromParsingShellItem2(string fullPath, out ulong cacheId)
            {
                cacheId = 0;
                Guid iid2 = IID_IShellItem2;
                IntPtr itemPtr = IntPtr.Zero;
                IShellItem2? item2 = null;

                try
                {
                    int hr = SHCreateItemFromParsingName(fullPath, IntPtr.Zero, ref iid2, out itemPtr);
                    if (hr < 0 || itemPtr == IntPtr.Zero)
                        return false;

                    item2 = (IShellItem2)Marshal.GetObjectForIUnknown(itemPtr);
                    PROPERTYKEY key = PkeyThumbnailCacheId;
                    hr = item2.GetUInt64(ref key, out ulong val);
                    if (hr >= 0 && val != 0)
                    {
                        cacheId = val;
                        return true;
                    }
                    return false;
                }
                catch
                {
                    return false;
                }
                finally
                {
                    if (item2 != null && Marshal.IsComObject(item2))
                    {
                        try { Marshal.ReleaseComObject(item2); } catch { }
                    }
                    if (itemPtr != IntPtr.Zero)
                    {
                        Marshal.Release(itemPtr);
                    }
                }
            }

            public void Dispose()
            {
                if (_disposed)
                    return;

                _disposed = true;
                foreach (IntPtr ptr in _parentCache.Values)
                {
                    if (ptr != IntPtr.Zero)
                    {
                        try { Marshal.Release(ptr); } catch { }
                    }
                }
                _parentCache.Clear();
                _parentInsertionOrder.Clear();
            }
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            ref Guid riid,
            out IntPtr ppv);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int SHCreateItemFromRelativeName(
            IntPtr psiParent,
            [MarshalAs(UnmanagedType.LPWStr)] string pszName,
            IntPtr pbc,
            ref Guid riid,
            out IntPtr ppv);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int SHGetPropertyStoreFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            uint flags,
            ref Guid riid,
            out IntPtr ppv);

        [DllImport("ole32.dll")]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        private static extern int PropVariantClear(ref PROPVARIANT pvar);

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPERTYKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PROPVARIANT
        {
            [FieldOffset(0)]
            public ushort vt;
            [FieldOffset(8)]
            public ulong uhVal;
        }

        [ComImport]
        [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            [PreserveSig]
            int GetCount(out uint cProps);

            [PreserveSig]
            int GetAt(uint iProp, out PROPERTYKEY pkey);

            [PreserveSig]
            int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);

            [PreserveSig]
            int SetValue(ref PROPERTYKEY key, ref PROPVARIANT propvar);

            [PreserveSig]
            int Commit();
        }

        [ComImport]
        [Guid("7e9fb0d3-919f-4307-ab2e-9b1860310c93")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem2
        {
            [PreserveSig]
            int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);

            [PreserveSig]
            int GetParent(out IntPtr ppsi);

            [PreserveSig]
            int GetDisplayName(uint sigdnName, out IntPtr ppszName);

            [PreserveSig]
            int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);

            [PreserveSig]
            int Compare(IntPtr psi, uint hint, out int piOrder);

            [PreserveSig]
            int GetPropertyStore(uint flags, ref Guid riid, out IntPtr ppv);

            [PreserveSig]
            int GetPropertyStoreWithCreateObject(uint flags, IntPtr punkCreateObject, ref Guid riid, out IntPtr ppv);

            [PreserveSig]
            int GetPropertyStoreForKeys(IntPtr rgKeys, uint cKeys, uint flags, ref Guid riid, out IntPtr ppv);

            [PreserveSig]
            int GetPropertyDescriptionList(ref PROPERTYKEY keyType, ref Guid riid, out IntPtr ppv);

            [PreserveSig]
            int Update(IntPtr pbc);

            [PreserveSig]
            int GetProperty(ref PROPERTYKEY key, out PROPVARIANT ppropvar);

            [PreserveSig]
            int GetCLSID(ref PROPERTYKEY key, out Guid pclsid);

            [PreserveSig]
            int GetFileTime(ref PROPERTYKEY key, out long pft);

            [PreserveSig]
            int GetInt32(ref PROPERTYKEY key, out int pi);

            [PreserveSig]
            int GetString(ref PROPERTYKEY key, out IntPtr ppsz);

            [PreserveSig]
            int GetUInt32(ref PROPERTYKEY key, out uint pui);

            [PreserveSig]
            int GetUInt64(ref PROPERTYKEY key, out ulong pull);
        }
    }
}
