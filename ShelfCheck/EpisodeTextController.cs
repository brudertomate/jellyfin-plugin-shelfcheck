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

    [HttpPost("Preview")]
    public IActionResult Preview() => Result(sync.Start(false));

    [HttpPost("Apply/{id:long}")]
    public IActionResult Apply(long id) => Result(sync.Start(true, id));

    [HttpPost("Abort")]
    public IActionResult Abort() { sync.Abort(); return NoContent(); }

    [HttpGet("Report")]
    public IActionResult Report([FromQuery] string? status, [FromQuery] int offset = 0) => Ok(store.Report(status, offset));

    private IActionResult Result(string? error) => error is null ? NoContent() : Conflict(new { Message = error });
}
