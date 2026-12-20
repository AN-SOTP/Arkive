namespace Arkive.Core.Audio;

/// <summary>Band-limited interpolation for segments that must share an existing output clock.</summary>
internal sealed class MusicRateConverter
{
    private const int Phases = 1024;
    private readonly int _input, _output, _radius;
    private readonly double[][] _weights = new double[Phases + 1][];

    public MusicRateConverter(int input, int output)
    {
        _input = input;
        _output = output;
        double ratio = Math.Min(1, (double)output / input);
        _radius = Math.Clamp((int)Math.Ceiling(64 / ratio), 64, 512);
        double cutoff = .955 * ratio;
        // Precompute a Blackman-windowed sinc and normalize the DC gain at each phase.
        for (int phase = 0; phase <= Phases; phase++)
        {
            var table = _weights[phase] = new double[_radius * 2];
            double sum = 0;
            for (int i = 0; i < table.Length; i++)
            {
                double x = Math.PI * (i - _radius + 1 - (double)phase / Phases);
                double window = .42 + .5 * Math.Cos(x / _radius) + .08 * Math.Cos(2 * x / _radius);
                sum += table[i] = window * (x == 0 ? cutoff : Math.Sin(cutoff * x) / x);
            }
            for (int i = 0; i < table.Length; i++) table[i] /= sum;
        }
    }

    // Use absolute frame positions so seeking and changing callback size cannot introduce drift.
    public void Mix(float[] source, int channels, int position, Span<float> destination)
    {
        int frames = source.Length / channels;
        for (int at = 0; at < destination.Length; at += channels, position++)
        {
            long numerator = (long)position * _input;
            int first = (int)(numerator / _output) - _radius + 1;
            double phase = (double)(numerator % _output) * Phases / _output;
            int index = (int)phase;
            var a = _weights[index];
            var b = _weights[index + 1];
            double fraction = phase - index;
            int start = Math.Max(0, -first);
            int end = Math.Min(a.Length, frames - first);
            for (int c = 0; c < channels; c++)
            {
                double sum = 0;
                for (int i = start; i < end; i++)
                    sum += source[(first + i) * channels + c] * (a[i] + (b[i] - a[i]) * fraction);
                destination[at + c] += (float)sum;
            }
        }
    }
}
