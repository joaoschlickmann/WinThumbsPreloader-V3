#nullable enable
using System;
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
    }
}
