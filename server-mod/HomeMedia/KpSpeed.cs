using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Newtonsoft.Json;
using Shared;

namespace HomeMedia;

public class KpSpeedController : BaseController
{
    [HttpGet, AllowAnonymous, Route("kp/test/servers")]
    public ActionResult Servers() => new ContentResult
    {
        Content = JsonConvert.SerializeObject(new { error = "open_kinopub_in_browser" }),
        ContentType = "application/json; charset=utf-8",
        StatusCode = 410
    };
}
