using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ShelfCheck;

[ApiController]
[Route("ShelfCheck/SeasonIds")]
[Authorize(Policy = Policies.RequiresElevation)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SeasonIdController(SeasonIdAudit audit, SeasonIdStore store) : ControllerBase
{
    [HttpGet] public IActionResult Status() => Ok(audit.Status());
    [HttpPut("Settings")] public IActionResult Settings([FromBody] SeasonIdSettings settings) => Result(audit.Configure(settings));
    [HttpPost("Start")] public IActionResult Start() => Result(audit.Start());
    [HttpPost("Resume")] public IActionResult Resume() => Result(audit.Start(true));
    [HttpPost("Pause")] public IActionResult Pause() { audit.Pause(); return NoContent(); }
    [HttpPost("Abort")] public IActionResult Abort() { audit.Abort(); return NoContent(); }
    [HttpGet("Report")]
    public IActionResult Report([FromQuery] Guid? run, [FromQuery] string? status, [FromQuery] string? provider,
        [FromQuery] string? search, [FromQuery] int offset = 0) => Ok(store.Report(run, status, provider, search, offset));
    private IActionResult Result(string? error) => error is null ? NoContent() : Conflict(new { Message = error });
}
