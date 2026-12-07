using Microsoft.AspNetCore.Mvc;
using System.Data;
using System.Diagnostics;
using System.Text;
using static Arbiter.GameMonitorService;

namespace Arbiter.Controllers;

[ApiController]
[Route("[controller]")]
public class StartGameController : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> PostAsync([FromBody] StartGameRequest request)
    {
        /* validation check start */
        if (!Request.Headers.TryGetValue("Authorization", out var authHeader))
            return Error.Create(401, "Unauthorized");

        var AccessKey = Configuration.GetStringFlag("DFStringAccessKey");
        var token = authHeader.ToString();

        if (!token.StartsWith("Bearer ") || token.Substring("Bearer ".Length).Trim() != AccessKey) {
            return Error.Create(401, "Unauthorized");
        }
        /* validation check end */

        var args = Helper.ParseArguments(request.Arguments);
        var script = ScriptResolver.GetScript("gameserver");
        var jobId = Guid.NewGuid().ToString();

        if (request == null)
            return Error.Create(400, "BadRequest");

        if (request.Id <= 0)
            return Error.Create(400, "BadRequest");

        try
        {
            var rcc = RCCService.Start(Helper.GetAvailablePort(Configuration.GetIntFlag("DFIntRCCServiceMinPort"), Configuration.GetIntFlag("DFIntRCCServiceMaxPort"), "TCP")); // THIS IS BULLSHIT
            if (rcc == null)
                return Error.Create(503, "ServiceUnavailable");

            try {
                await RCCServicePool.WaitForReady(rcc);
            } catch {
                rcc.Kill();
                RCCServicePool.Kill(rcc, rcc.Process.Id);
                return Error.Create(503, "ServiceUnavailable");
            }

            RCCServicePool.RegisterProcess(rcc);

            int raknetPort;
            int publicPort;
            ReverseProxy? proxy = null;

            if (Configuration.GetFlag("FFlagUseReverseProxy"))
            {
                raknetPort = Helper.GetAvailablePort(Configuration.GetIntFlag("DFIntGameServerMinPort"), Configuration.GetIntFlag("DFIntGameServerMaxPort"), "UDP");
                int proxyPort = Helper.GetGameServerPort();

                proxy = new ReverseProxy(proxyPort, raknetPort);
                proxy.Start();

                Logger.Debug($"Reverse proxy enabled: public={proxyPort}, internal={raknetPort}");

                publicPort = proxyPort;
            }
            else
            {
                raknetPort = Helper.GetAvailablePort(Configuration.GetIntFlag("DFIntGameServerMinPort"), Configuration.GetIntFlag("DFIntGameServerMaxPort"), "UDP");
                //raknetPort = Helper.GetGameServerPort();
                publicPort = raknetPort;

                Logger.Debug($"Reverse proxy disabled: public={publicPort}");
            }

            // we need to pass on args to gameserver
            args.Insert(0, LuaValue.FromNumber(raknetPort)); // gameserver port
            args.Insert(1, LuaValue.FromNumber(request.Id)); // placeid
            args.Insert(2, LuaValue.FromString(jobId)); // jobId

            if (Configuration.GetFlag("FFlagRCCServiceOnlySpeaksJSON")) {
                script = Helper.ProcessArguments(script, args);
            }

            /*_ = Task.Run(() =>
            {*/
            await SOAP.Send(
                port: rcc.Port,
                script: script,
                action: "OpenJobEx",
                jobId: jobId,
                arguments: args,
                expirationInSeconds: Configuration.GetIntFlag("FIntGameServerExpirationInSeconds"),
                cores: Math.Max(1, Health.GetPhysicalCoreCount() / Process.GetProcessesByName(Configuration.GetStringFlag("FStringRCCServiceName")).Length),
                category: Math.Max(3, 65535)
            );
            //});

            GameMonitorService.Insert(new GMSJob
            {
                JobId = jobId,
                Port = publicPort,
                SOAP = rcc.Port,
                PlaceId = request.Id,
                Pid = rcc.Process.Id,
            });

            return Ok(new
            {
                jobId = jobId,
                port = publicPort,
                pid = rcc.Process.Id
            });
        }
        catch (Exception ex)
        {
            return Error.Create(500, ex.Message);
        }
    }
}

public sealed class StartGameRequest
{
    public long Id { get; set; }

    // ["string", 67, true]
    public List<object> Arguments { get; set; } = new();
}