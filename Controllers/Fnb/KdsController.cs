using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SnowmeetApi.Services.Fnb.Kds;

namespace SnowmeetApi.Controllers.Fnb;

[ApiController]
[AllowAnonymous]
[Route("api/Kds")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class KdsController(KdsSnapshotSource source, KdsBoardService board) : ControllerBase
{
    [HttpGet("Orders")]
    public async Task<KdsBoard> Orders(CancellationToken ct) => board.View(await source.ReadAsync(ct));

    [HttpPost("Refresh")]
    [Consumes("application/json")]
    public ActionResult<KdsRefreshStatus> Refresh()
    {
        var status = source.StartRefresh();
        return status.State == "running" ? Accepted(status) : Ok(status);
    }

    [HttpGet("Refresh/{id:guid}")]
    public ActionResult<KdsRefreshStatus> RefreshStatus(Guid id) =>
        source.GetRefresh(id) is { } status ? Ok(status) : NotFound();

    [HttpPost("DishProgress")]
    [Consumes("application/json")]
    public async Task<IActionResult> DishProgress(KdsDishCommand command, CancellationToken ct) =>
        Result(board.Move(await source.ReadAsync(ct), command));

    [HttpPost("AdvanceRow")]
    [Consumes("application/json")]
    public async Task<IActionResult> AdvanceRow(KdsRowCommand command, CancellationToken ct) =>
        Result(board.AdvanceRow(await source.ReadAsync(ct), command));

    [HttpPost("CookBatch")]
    [Consumes("application/json")]
    public async Task<IActionResult> CookBatch(KdsBatchCommand command, CancellationToken ct) =>
        Result(board.Batch(await source.ReadAsync(ct), command));

    IActionResult Result(string? error) => error == null ? Ok() : Conflict(new { message = error });
}
