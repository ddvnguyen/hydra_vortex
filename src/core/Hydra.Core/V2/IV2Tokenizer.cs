namespace Hydra.Core.V2;

/// <summary>
/// Exact GGUF tokenizer seam. The production implementation P/Invokes
/// libllama.so with vocab_only=true — no C# BPE or Jinja reimplementation —
/// so Main's token IDs cannot drift from the Head/engine's template.
/// </summary>
public interface IV2Tokenizer : IDisposable
{
    /// <summary>Render the model's chat template and tokenize to exact GGUF token IDs.</summary>
    int[] TokenizeChat(IReadOnlyList<Dictionary<string, object>> messages);

    string LibraryPath { get; }
}
