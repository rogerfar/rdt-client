using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RdtClient.Data.Models.Internal;
using RdtClient.Service.Services;

namespace RdtClient.Web.Controllers;

[Authorize(Policy = "AuthSetting")]
[Route("Api/Capabilities")]
public class CapabilitiesController(IDirectDownloadCapabilityCache capabilityCache) : Controller
{
    [HttpGet]
    [Route("DirectDownloads")]
    public async Task<ActionResult<DirectDownloadCapabilities>> DirectDownloads(CancellationToken cancellationToken)
    {
        return Ok(await capabilityCache.Get(cancellationToken));
    }
}
