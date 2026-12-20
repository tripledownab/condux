using Condux.Core.Http;

namespace Condux.ControlPlane.Endpoints;

/// <summary>
/// How many symbol maps one control-plane parses and writes to Postgres at once, Flutter obfuscation maps and
/// R8 mappings alike. A map is written row by row, which takes seconds for a large one, and parsing one holds
/// a string per name or class beside its body.
/// The body itself is already read and counted against the shared upload budget by the time a place is
/// taken, so a place is held only for that work, never for the time a sender takes to send.
/// </summary>
internal sealed class SymbolMapUploadGate() : AdmissionGate(Places)
{
    // An upload turned away answers 429, which the CI step's curl retries.
    private const int Places = 2;
}
