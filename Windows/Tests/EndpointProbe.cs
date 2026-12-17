using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Fari.Tests;

public static partial class RecordingTests
{
    // Use an independent reader in the endpoint's native format on the same
    // verified, synthetic cable. Only signal levels are logged. Never change
    // the endpoint volume, mute state, session level or default device.
    [SupportedOSPlatform("windows")]
    private sealed class EndpointProbe : IDisposable
    {
        private readonly MMDevice endpoint;
        private readonly WasapiLoopbackCapture capture;
        private float peak, meter;
        private int bytes;

        internal EndpointProbe(AudioEndpoint target)
        {
            CheckHost();
            Check(target.IsVirtual && target.IsDefault &&
                  target.Name.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase), "wrong probe device");
            using var enumerator = new MMDeviceEnumerator();
            endpoint = WindowsAudioCatalog.Open(enumerator, DataFlow.Render, target.Uid);
            Check(endpoint.ID == WindowsAudioCatalog.Default(enumerator, DataFlow.Render), "probe default changed");
            capture = new WasapiLoopbackCapture(endpoint);
            var format = capture.WaveFormat;
            var volume = endpoint.AudioEndpointVolume;
            Console.WriteLine($"endpoint label={target.Name} native={format} volume={volume.MasterVolumeLevelScalar} mute={volume.Mute} " +
                              $"hardware={volume.HardwareSupport} channels={format.Channels} rate={format.SampleRate}");
            capture.DataAvailable += (_, e) =>
            {
                bytes += e.BytesRecorded;
                if (format.BitsPerSample == 32)
                    foreach (float sample in MemoryMarshal.Cast<byte,float>(e.Buffer.AsSpan(0, e.BytesRecorded)))
                        peak = Math.Max(peak, Math.Abs(sample));
                else if (format.BitsPerSample == 16)
                    foreach (short sample in MemoryMarshal.Cast<byte,short>(e.Buffer.AsSpan(0, e.BytesRecorded)))
                        peak = Math.Max(peak, Math.Abs(sample / 32768f));
                meter = Math.Max(meter, endpoint.AudioMeterInformation.MasterPeakValue);
            };
            capture.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null) Console.WriteLine($"independent_probe_error={e.Exception.HResult:X8}");
            };
            capture.StartRecording();
        }

        public void Dispose()
        {
            capture.Dispose();
            endpoint.Dispose();
            Console.WriteLine($"independent_probe bytes={bytes} peak={peak:F7} endpoint_meter={meter:F7}");
        }
    }
}
