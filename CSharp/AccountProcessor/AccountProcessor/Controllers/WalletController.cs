using AccountProcessor.Core;
using AccountProcessor.Core.Services;
using AccountProcessor.Core.Wallet;
using Microsoft.AspNetCore.Mvc;

namespace AccountProcessor.Controllers;

[ApiController]
[Route("[controller]")]
public class WalletController(IWalletMonthEndService monthEnd) : ControllerBase
{
    /// <summary> Applies unambiguous once-only Slack picks to the given month's bank transactions </summary>
    [HttpPost("applypicks")]
    public async Task<ActionResult<WalletMonthEndResult>> ApplyPicks([FromBody] CategoriseRequest request, CancellationToken ct)
    {
        var result = await monthEnd.ApplyPicksAsync(request, ct);
        return result.IsSuccess
            ? Ok(result.Result)
            : BadRequest(result.Error);
    }
}
