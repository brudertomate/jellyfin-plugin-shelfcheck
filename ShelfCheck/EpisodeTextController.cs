using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ShelfCheck;

[ApiController]
[Route("ShelfCheck/Episodes")]
[Authorize(Policy = Policies.RequiresElevation)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class EpisodeTextController(EpisodeTextSync sync, EpisodeTextStore store) : ControllerBase
{
    [HttpGet]
    public IActionResult Status() => Ok(sync.Status());

    [HttpPut("Settings")]
    public IActionResult Settings([FromBody] EpisodeTextSettings settings) => Result(sync.Configure(settings));

    [HttpPost("Start")]
    public IActionResult Start() => Result(sync.Start());

    [HttpPost("Pause")]
    public IActionResult Pause() { sync.Pause(); return NoContent(); }

    [HttpPost("Resume")]
    public IActionResult Resume() => Result(sync.Start(true));

    [HttpPost("Preview")]
    public IActionResult Preview() => Legacy();

    [HttpPost("Apply/{id:long}")]
    public IActionResult Apply(long id) => Legacy();

    private IActionResult Legacy() => Conflict(new { Message = "Der Vorschau-Ablauf wurde ersetzt. Lade die Seite neu und starte ‚Episodentexte prüfen‘. Alte Vorschläge werden dabei verworfen; neue passende Texte werden direkt gespeichert." });

    [HttpPost("Abort")]
    public IActionResult Abort() { sync.Abort(); return NoContent(); }

    [HttpGet("Report")]
    public IActionResult Report([FromQuery] string? status, [FromQuery] int offset = 0) => Ok(store.Report(status, offset));

    private IActionResult Result(string? error) => error is null ? NoContent() : Conflict(new { Message = error });
}
