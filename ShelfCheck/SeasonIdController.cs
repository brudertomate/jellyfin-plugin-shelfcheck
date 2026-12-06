using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace ShelfCheck;

[ApiController]
[Route("ShelfCheck/SeasonIds")]
[Authorize(Policy = Policies.RequiresElevation)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SeasonIdController(SeasonIdAudit audit, SeasonIdStore store, SeasonIdRepair repair, SeasonRepairStore repairs) : ControllerBase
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
    [HttpGet("Repairs")] public IActionResult Repairs() => Ok(repair.Status());
    [HttpGet("Repairs/{id:guid}")] public IActionResult RepairReport(Guid id, [FromQuery] int offset = 0) => Ok(repairs.Report(id, offset));
    [HttpPost("Repairs/Start")] public IActionResult StartDirectRepair([FromBody] SeasonRepairRequest request) => Result(repair.StartDirect(request));
    [HttpPost("Repairs/Preview")] public IActionResult PreviewRepair([FromBody] SeasonRepairRequest request) => Plan(() => repair.Preview(request));
    [HttpPost("Repairs/{id:guid}/UndoPreview")] public IActionResult UndoPreview(Guid id) => Plan(() => repair.PreviewUndo(id));
    [HttpPost("Repairs/{id:guid}/Start")] public IActionResult StartRepair(Guid id) => Result(repair.Start(id));
    [HttpPost("Repairs/{id:guid}/Resume")] public IActionResult ResumeRepair(Guid id) => Result(repair.Start(id, true));
    [HttpPost("Repairs/Pause")] public IActionResult PauseRepair() { repair.Pause(); return NoContent(); }
    [HttpPost("Repairs/Abort")] public IActionResult AbortRepair() { repair.Abort(); return NoContent(); }
    private IActionResult Plan(Func<SeasonRepairReport> prepare)
    {
        try { return Ok(prepare()); } catch (SeasonRepairConflict ex) { return Conflict(new { Message = ex.Message }); }
    }
    private IActionResult Result(string? error) => error is null ? NoContent() : Conflict(new { Message = error });
}
