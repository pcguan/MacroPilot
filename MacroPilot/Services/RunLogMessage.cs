using System.Runtime.CompilerServices;

namespace MacroPilot.Services;

/// <summary>Do not evaluate interpolated expressions when the selected log level excludes them.</summary>
[InterpolatedStringHandler]
internal ref struct RunLogMessage
{
    private DefaultInterpolatedStringHandler _builder;
    internal bool Enabled { get; }
    public RunLogMessage(int literalLength, int formattedCount, MacroRunner runner, string level, out bool enabled)
    {
        Enabled = enabled = runner.WantsLog(level);
        _builder = enabled ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
    }
    public void AppendLiteral(string text) => _builder.AppendLiteral(text);
    public void AppendFormatted<T>(T value) => _builder.AppendFormatted(value);
    public void AppendFormatted<T>(T value, string? format) => _builder.AppendFormatted(value, format);
    public void AppendFormatted<T>(T value, int alignment, string? format = null) => _builder.AppendFormatted(value, alignment, format);
    public string GetText() => _builder.ToStringAndClear();
}
