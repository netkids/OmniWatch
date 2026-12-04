using System.Buffers.Binary;

namespace OmniWatch.Media;

/// <summary>
/// Real-time low-latency voice noise reduction DSP tailored for 8kHz/16kHz DVR microphones:
///   1. DC offset blocker
///   2. 2nd-order Butterworth high-pass (180 Hz) -> removes 50/60Hz AC hum & low-frequency rumble
///   3. 2nd-order Butterworth low-pass (3400 Hz) -> removes ADPCM high-frequency hiss
///   4. Adaptive noise-floor tracker + smooth soft-knee expander/gate -> suppresses background static
/// </summary>
public sealed class VoiceNoiseReducer
{
    private int _configuredSampleRate;

    // DC blocker state
    private double _dcPrevIn;
    private double _dcPrevOut;

    // 2nd-order Biquad High-Pass (180 Hz)
    private double _hpB0, _hpB1, _hpB2, _hpA1, _hpA2;
    private double _hpZ1, _hpZ2;

    // 2nd-order Biquad Low-Pass (3400 Hz)
    private double _lpB0, _lpB1, _lpB2, _lpA1, _lpA2;
    private double _lpZ1, _lpZ2;

    // Adaptive noise floor & smooth gate envelope
    private double _noiseFloorRms = 0.012;
    private double _gateGain = 1.0;

    public bool Enabled { get; set; } = true;

    public void Reset()
    {
        _dcPrevIn = 0;
        _dcPrevOut = 0;
        _hpZ1 = _hpZ2 = 0;
        _lpZ1 = _lpZ2 = 0;
        _noiseFloorRms = 0.012;
        _gateGain = 1.0;
    }

    public void ProcessInPlace(byte[] pcm16Bytes, int sampleRate, float outputGain)
    {
        if (pcm16Bytes.Length < 2)
            return;

        if (sampleRate <= 0) sampleRate = 8000;
        if (_configuredSampleRate != sampleRate)
        {
            ConfigureFilters(sampleRate);
            _configuredSampleRate = sampleRate;
        }

        var span = pcm16Bytes.AsSpan();
        var count = span.Length / 2;

        if (!Enabled)
        {
            // Bypass noise filter, only apply gain + soft-limiter
            for (var i = 0; i < count; i++)
            {
                var s = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(i * 2, 2)) / 32768.0;
                var boosted = Math.Tanh(s * outputGain);
                BinaryPrimitives.WriteInt16LittleEndian(
                    span.Slice(i * 2, 2),
                    (short)Math.Clamp((int)Math.Round(boosted * 32767.0), short.MinValue, short.MaxValue));
            }
            return;
        }

        // First pass: DC block + 180Hz HPF + 3400Hz LPF into float scratch & measure frame RMS
        var filtered = count <= 1024 ? stackalloc double[count] : new double[count];
        double sumSq = 0;

        for (var i = 0; i < count; i++)
        {
            double x = BinaryPrimitives.ReadInt16LittleEndian(span.Slice(i * 2, 2)) / 32768.0;

            // 1. DC Blocker
            double dc = x - _dcPrevIn + 0.995 * _dcPrevOut;
            _dcPrevIn = x;
            _dcPrevOut = dc;

            // 2. High-Pass Biquad (180 Hz)
            double hp = _hpB0 * dc + _hpZ1;
            _hpZ1 = _hpB1 * dc - _hpA1 * hp + _hpZ2;
            _hpZ2 = _hpB2 * dc - _hpA2 * hp;

            // 3. Low-Pass Biquad (3400 Hz)
            double lp = _lpB0 * hp + _lpZ1;
            _lpZ1 = _lpB1 * hp - _lpA1 * lp + _lpZ2;
            _lpZ2 = _lpB2 * hp - _lpA2 * lp;

            filtered[i] = lp;
            sumSq += lp * lp;
        }

        double frameRms = Math.Sqrt(sumSq / Math.Max(1, count));

        // 4. Adaptive background noise floor tracking:
        //    Fast drop when environment gets quieter, very slow rise only when near floor (ignores speech bursts)
        if (frameRms < _noiseFloorRms)
        {
            _noiseFloorRms = 0.85 * _noiseFloorRms + 0.15 * frameRms;
        }
        else if (frameRms < _noiseFloorRms * 2.2)
        {
            _noiseFloorRms = 0.985 * _noiseFloorRms + 0.015 * frameRms;
        }
        _noiseFloorRms = Math.Clamp(_noiseFloorRms, 0.0025, 0.08);

        // Compute target gate attenuation (-22 dB floor when below threshold, 1.0 when voice present)
        double lowThresh = _noiseFloorRms * 1.45;
        double highThresh = _noiseFloorRms * 2.85;
        double targetGate;
        if (frameRms <= lowThresh)
        {
            targetGate = 0.08; // ~ -22 dB suppression of steady background static
        }
        else if (frameRms >= highThresh)
        {
            targetGate = 1.0;
        }
        else
        {
            double t = (frameRms - lowThresh) / Math.Max(1e-6, highThresh - lowThresh);
            // Smooth cubic ramp
            targetGate = 0.08 + 0.92 * (t * t * (3.0 - 2.0 * t));
        }

        // Fast attack (~8ms) so speech starts aren't clipped, gentle release (~220ms) so tails fade naturally
        double attackCoeff = Math.Exp(-1.0 / (sampleRate * 0.008));
        double releaseCoeff = Math.Exp(-1.0 / (sampleRate * 0.220));

        for (var i = 0; i < count; i++)
        {
            double coeff = targetGate > _gateGain ? attackCoeff : releaseCoeff;
            _gateGain = coeff * _gateGain + (1.0 - coeff) * targetGate;

            double cleaned = filtered[i] * _gateGain;
            double boosted = Math.Tanh(cleaned * outputGain);
            BinaryPrimitives.WriteInt16LittleEndian(
                span.Slice(i * 2, 2),
                (short)Math.Clamp((int)Math.Round(boosted * 32767.0), short.MinValue, short.MaxValue));
        }
    }

    private void ConfigureFilters(int sampleRate)
    {
        // High-pass at 180 Hz (Butterworth Q = 0.7071)
        ComputeBiquadHighPass(sampleRate, Math.Min(180.0, sampleRate * 0.2), 0.7071,
            out _hpB0, out _hpB1, out _hpB2, out _hpA1, out _hpA2);

        // Low-pass at 3400 Hz (clamped safely below Nyquist for 8kHz -> 3400Hz)
        double lpFreq = Math.Min(3400.0, sampleRate * 0.425);
        ComputeBiquadLowPass(sampleRate, lpFreq, 0.7071,
            out _lpB0, out _lpB1, out _lpB2, out _lpA1, out _lpA2);

        Reset();
    }

    private static void ComputeBiquadHighPass(double fs, double fc, double q,
        out double b0, out double b1, out double b2, out double a1, out double a2)
    {
        double w0 = 2.0 * Math.PI * fc / fs;
        double cosW0 = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * q);
        double a0 = 1.0 + alpha;

        b0 = ((1.0 + cosW0) / 2.0) / a0;
        b1 = -(1.0 + cosW0) / a0;
        b2 = ((1.0 + cosW0) / 2.0) / a0;
        a1 = (-2.0 * cosW0) / a0;
        a2 = (1.0 - alpha) / a0;
    }

    private static void ComputeBiquadLowPass(double fs, double fc, double q,
        out double b0, out double b1, out double b2, out double a1, out double a2)
    {
        double w0 = 2.0 * Math.PI * fc / fs;
        double cosW0 = Math.Cos(w0);
        double alpha = Math.Sin(w0) / (2.0 * q);
        double a0 = 1.0 + alpha;

        b0 = ((1.0 - cosW0) / 2.0) / a0;
        b1 = (1.0 - cosW0) / a0;
        b2 = ((1.0 - cosW0) / 2.0) / a0;
        a1 = (-2.0 * cosW0) / a0;
        a2 = (1.0 - alpha) / a0;
    }
}
