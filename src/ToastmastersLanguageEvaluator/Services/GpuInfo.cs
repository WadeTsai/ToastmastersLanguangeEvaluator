using System.Runtime.InteropServices;

namespace ToastmastersLanguageEvaluator.Services;

/// <summary>Queries the NVIDIA driver API (nvcuda.dll, shipped with the display driver) for device 0.</summary>
internal static partial class GpuInfo
{
    private const int CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MAJOR = 75;
    private const int CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MINOR = 76;

    [LibraryImport("nvcuda.dll")] private static partial int cuInit(uint flags);
    [LibraryImport("nvcuda.dll")] private static partial int cuDeviceGet(out int device, int ordinal);
    [LibraryImport("nvcuda.dll")] private static partial int cuDeviceGetAttribute(out int value, int attrib, int device);
    [LibraryImport("nvcuda.dll", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int cuDeviceGetName([Out] byte[] name, int len, int device);

    /// <summary>Returns (name, major, minor) or null when no CUDA driver/GPU is available.</summary>
    public static (string Name, int Major, int Minor)? Query()
    {
        try
        {
            if (cuInit(0) != 0 || cuDeviceGet(out int dev, 0) != 0) return null;
            cuDeviceGetAttribute(out int major, CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MAJOR, dev);
            cuDeviceGetAttribute(out int minor, CU_DEVICE_ATTRIBUTE_COMPUTE_CAPABILITY_MINOR, dev);
            var buf = new byte[256];
            cuDeviceGetName(buf, buf.Length, dev);
            string name = System.Text.Encoding.UTF8.GetString(buf).TrimEnd('\0');
            return (name, major, minor);
        }
        catch
        {
            return null; // nvcuda.dll missing → no NVIDIA driver
        }
    }
}
