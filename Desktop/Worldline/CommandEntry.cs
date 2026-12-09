using Avalonia.Media;

namespace GitOrbita.Desktop.Worldline;

/// <summary>One generated command row; depth controls the action affordance.</summary>
public sealed class CommandEntry
{
    public required CommandSuggestion Suggestion { get; init; }

    public required int Depth { get; init; }

    public string CommandText => this.Suggestion.CommandText;

    public string Description => this.Suggestion.Description;

    public string Detail => this.Suggestion.Detail;

    public string Badge => this.Suggestion.Verdict switch
    {
        "Advance" => "推进",
        "Rewrite" => "改写",
        "Erase" => "擦除",
        _ => this.Suggestion.Verdict,
    };

    public IBrush BadgeBrush => this.Suggestion.Verdict switch
    {
        "Advance" => new SolidColorBrush(Color.Parse("#7EE787")),
        "Rewrite" => new SolidColorBrush(Color.Parse("#FFD166")),
        "Erase" => new SolidColorBrush(Color.Parse("#FF6B6B")),
        _ => new SolidColorBrush(Color.Parse("#8AA4C8")),
    };

    public bool ShowAction => this.Depth is 1 or 2;

    public string ActionLabel => this.Depth == 1 ? "复制并打开终端" : "复制命令";
}
