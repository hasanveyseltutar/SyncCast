using System.Runtime.InteropServices;
using SyncCast.Models;

namespace SyncCast.Audio;

public static class WasapiDeviceCatalog
{
    public static List<AudioDeviceInfo> EnumerateRenderDevices()
    {
        var result = new List<AudioDeviceInfo>();
        if (!OperatingSystem.IsWindows())
            return result;

        int coHr = WasapiInterop.CoInitializeEx(IntPtr.Zero, WasapiInterop.COINIT_MULTITHREADED);
        bool shouldUninit = coHr == 0 || coHr == 1; // S_OK or S_FALSE

        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        string? defaultId = null;

        try
        {
            enumerator = WasapiInterop.CreateDeviceEnumerator();

            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out var defaultDev) >= 0 && defaultDev != null)
            {
                try
                {
                    if (defaultDev.GetId(out var id) >= 0)
                        defaultId = id;
                }
                finally
                {
                    Marshal.ReleaseComObject(defaultDev);
                }
            }

            if (enumerator.EnumAudioEndpoints(EDataFlow.eRender, WasapiInterop.DEVICE_STATE_ACTIVE, out collection) < 0 || collection == null)
                return result;

            if (collection.GetCount(out uint count) < 0)
                return result;

            for (uint i = 0; i < count; i++)
            {
                if (collection.Item(i, out var dev) < 0 || dev == null)
                    continue;

                try
                {
                    if (dev.GetId(out var id) < 0 || string.IsNullOrEmpty(id))
                        continue;

                    string name = WasapiInterop.GetDeviceFriendlyName(dev);
                    int sampleRate = 48000;
                    int channels = 2;

                    var iidAudioClient = WasapiInterop.IID_IAudioClient;
                    if (dev.Activate(ref iidAudioClient, WasapiInterop.CLSCTX_ALL, IntPtr.Zero, out var obj) >= 0 && obj is IAudioClient client)
                    {
                        try
                        {
                            if (client.GetMixFormat(out IntPtr fmtPtr) >= 0 && fmtPtr != IntPtr.Zero)
                            {
                                try
                                {
                                    var parsed = WasapiInterop.ParseWaveFormat(fmtPtr);
                                    sampleRate = parsed.SampleRate;
                                    channels = parsed.Channels;
                                }
                                finally
                                {
                                    Marshal.FreeCoTaskMem(fmtPtr);
                                }
                            }
                        }
                        finally
                        {
                            Marshal.ReleaseComObject(client);
                        }
                    }

                    result.Add(new AudioDeviceInfo(
                        Id: id,
                        Name: name,
                        IsDefault: string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase),
                        SampleRate: sampleRate,
                        Channels: channels
                    ));
                }
                finally
                {
                    Marshal.ReleaseComObject(dev);
                }
            }
        }
        catch
        {
            // Return whatever devices were discovered without crashing
        }
        finally
        {
            if (collection != null) Marshal.ReleaseComObject(collection);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
            if (shouldUninit) WasapiInterop.CoUninitialize();
        }

        // Put default device first
        result.Sort((a, b) => b.IsDefault.CompareTo(a.IsDefault));
        return result;
    }
}
