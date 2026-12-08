using HSMServer.Attributes;
using HSMServer.Authentication;
using HSMServer.Constants;
using HSMServer.Core.Cache;
using HSMServer.Middleware;
using HSMServer.Model.Agent;
using HSMServer.ServerConfiguration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System;
using System.IO;
using System.Security.Cryptography;

namespace HSMServer.Controllers
{
    /// <summary>
    /// Per-product HSM Agent download (epic #1167, W6/W7). The admin opens a product, clicks "Download
    /// Windows agent", and gets a zip with the byte-identical signed exe + a generated config.json
    /// (this server's address + the product's access key) + silent install scripts. The server ONLY
    /// generates + serves the zip — it is not an installer; the client install is the C++ exe's own
    /// <c>--install</c> (no .NET/MSI on the client).
    ///
    /// The agent's manual update (#2026) reads two endpoints served here: <c>GET /api/agent/version</c>
    /// (version manifest, no authentication) and <c>GET /api/agent/exe</c> (binary download,
    /// Key-header auth). An administrator runs <c>hsm-agent.exe --update</c> on the machine; the
    /// server only serves the binary and never pushes an update to an agent.
    ///
    /// The release signature (#2117, ADR-0028) is handed on with the binary and decides nothing here:
    /// the manifest names the staged <c>hsm-agent.exe.sig</c> and the bundle carries it, and the agent
    /// and the install script are what check it.
    /// </summary>
    [Authorize]
    [Route("api/[controller]")]
    public class AgentController : BaseController
    {
        private static readonly NLog.Logger _logger = NLog.LogManager.GetCurrentClassLogger();

        private readonly ITreeValuesCache _cache;
        private readonly IServerConfig _config;
        private readonly IWebHostEnvironment _environment;


        public AgentController(IUserManager userManager, ITreeValuesCache cache, IServerConfig config, IWebHostEnvironment environment)
            : base(userManager)
        {
            _cache = cache;
            _config = config;
            _environment = environment;
        }


        [HttpGet("installer")]
        [AuthorizeIsAdmin]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)] // the bundle carries a bearer key
        public IActionResult Installer(Guid productId)
        {
            if (!_cache.TryGetProduct(productId, out var product))
                return NotFound("Product not found.");

            var key = AgentKeySelector.Select(product);
            if (key is null)
                return BadRequest("This product has no usable access key. Create one with send-data permission first.");

            // Without a web root there is no wwwroot/agent/ to read from; report the same graceful 503
            // as a missing binary instead of silently probing a relative "agent/hsm-agent.exe".
            if (string.IsNullOrEmpty(_environment.WebRootPath))
                return StatusCode(StatusCodes.Status503ServiceUnavailable, AgentInstallerBundle.NotStagedMessage);

            var exePath = Path.Combine(_environment.WebRootPath, "agent", AgentInstallerBundle.ExeName);

            byte[] exeBytes;
            try
            {
                // Read directly (no separate File.Exists check) so a missing/locked exe — including the
                // race where it is removed between the check and the read — is the same graceful 503.
                exeBytes = System.IO.File.ReadAllBytes(exePath);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, AgentInstallerBundle.NotStagedMessage);
            }

            // #2117: the signature staged next to the exe, when there is one. Without it the bundle is
            // built all the same and says so, and its install script installs nothing from it.
            var signature = ReleaseSignature.ReadSignature(exePath);

            var (address, port) = AgentConnectionResolver.Resolve(
                _config.Agent.ExternalConnectionUrl, AgentConnectionResolver.FallbackPortFromHost(Request.Host.Port, _config.Kestrel.Port), Request.Scheme, Request.Host.Host);
            // README.txt (#1559) points at the Downloads page this admin can reach, preselecting this product.
            var downloadsPageUrl = Url.Action(ViewConstants.IndexAction, ViewConstants.DownloadsController, new { productId }, Request.Scheme);
            var options = new AgentBundleOptions(address, port, key.Id.ToString(), _config.Agent.AllowUntrustedCertificate, _config.Agent.EnableTopCpuProcesses, downloadsPageUrl);
            var zip = AgentInstallerBundle.BuildZip(exeBytes, options, signature);

            _logger.Info($"{CurrentUser?.Name} downloaded the HSM Agent bundle for product '{product.DisplayName}' ({productId}).");

            return File(zip, "application/zip", $"hsm-agent-{Sanitize(product.DisplayName)}.zip");
        }


        /// <summary>
        /// Per-product Linux probe download (#1424): a .tar.gz with the byte-identical released .deb, a
        /// generated config.json (no key inside), the key in its own file, the server's public leaf certificate
        /// when this server terminates TLS itself, and install.sh/uninstall.sh. Same guard, key selection
        /// and address resolution as the Windows <see cref="Installer"/>.
        /// </summary>
        [HttpGet("linux-installer")]
        [AuthorizeIsAdmin]
        [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)] // the bundle carries a bearer key
        public IActionResult LinuxInstaller(Guid productId)
        {
            if (!_cache.TryGetProduct(productId, out var product))
                return NotFound("Product not found.");

            var key = AgentKeySelector.Select(product);
            if (key is null)
                return BadRequest("This product has no usable access key. Create one with send-data permission first.");

            // Cheapest and most basic blocker first: a server without a staged package (the state until the
            // first probe-v* release) answers 503 before anything else is looked at.
            if (string.IsNullOrEmpty(_environment.WebRootPath))
                return StatusCode(StatusCodes.Status503ServiceUnavailable, LinuxProbeInstallerBundle.NotStagedMessage);

            var stagingDir = Path.Combine(_environment.WebRootPath, LinuxProbeInstallerBundle.StagingFolder);
            string packageName;
            try
            {
                packageName = LinuxProbeInstallerBundle.SelectStagedPackage(Directory.EnumerateFiles(stagingDir));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                packageName = null;
            }

            if (packageName is null)
                return StatusCode(StatusCodes.Status503ServiceUnavailable, LinuxProbeInstallerBundle.NotStagedMessage);

            var (address, port) = AgentConnectionResolver.Resolve(
                _config.Agent.ExternalConnectionUrl, AgentConnectionResolver.FallbackPortFromHost(Request.Host.Port, _config.Kestrel.Port), Request.Scheme, Request.Host.Host);

            var addressError = LinuxProbeInstallerBundle.ValidateServerAddress(address);
            if (addressError is not null)
                return BadRequest(addressError);

            // Whose certificate the probe will verify: this server's only when Kestrel terminated the TLS
            // the client saw. A request forwarded by a configured trusted proxy (the bundled Caddy, #1427)
            // was terminated there, even though the proxy-to-Kestrel hop is HTTPS too.
            // The certificate instance Kestrel installed at startup is read before IsBundledDefault, which
            // its loading sets: a certificate saved in settings but not yet applied by a restart is ignored.
            var serverTerminatesTls = LinuxProbeServerCa.ServerTerminatesClientTls(
                HttpContext.Features.Get<ITlsHandshakeFeature>() is not null,
                ConnectionPeerMiddleware.CameThroughTrustedProxy(HttpContext));

            var (caDecision, serverCa) = LinuxProbeServerCa.Resolve(
                serverTerminatesTls,
                () => (_config.ServerCertificate.Certificate, _config.ServerCertificate.IsBundledDefault));
            if (caDecision == LinuxProbeCaDecision.RefuseBundledDefault)
                return BadRequest(LinuxProbeServerCa.BundledDefaultMessage);
            if (caDecision == LinuxProbeCaDecision.OmitUnreadable)
                _logger.Warn($"Linux probe bundle for product '{product.DisplayName}' ({productId}) ships without server-ca.pem: the server certificate could not be read, so a probe will only connect if that certificate is already trusted on its host.");

            byte[] package;
            try
            {
                package = System.IO.File.ReadAllBytes(Path.Combine(stagingDir, packageName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, LinuxProbeInstallerBundle.NotStagedMessage);
            }

            // #2117: the signature staged next to the package, when there is one. install.sh installs
            // nothing without it.
            var signature = ReleaseSignature.ReadSignature(Path.Combine(stagingDir, packageName));

            var bundle = LinuxProbeInstallerBundle.BuildTarGz(
                LinuxProbeInstallerBundle.BundleFolderName(product.DisplayName), packageName, package,
                new LinuxProbeBundleOptions(address, port, key.Id.ToString(), serverCa, _config.Agent.EnableTopCpuProcesses), signature);

            _logger.Info($"{CurrentUser?.Name} downloaded the HSM Linux probe bundle for product '{product.DisplayName}' ({productId}).");

            return File(bundle, "application/gzip", LinuxProbeInstallerBundle.BundleFileName(product.DisplayName));
        }


        /// <summary>
        /// Version manifest of the staged agent: its version and SHA-256, read by
        /// <c>hsm-agent.exe --check-update</c> and <c>--update</c> (#2026). No authentication — version
        /// info is not sensitive, and the binary itself asks for a key. Returns 503 when no exe is
        /// staged.
        /// <c>signature</c> (#2117) is the staged <c>hsm-agent.exe.sig</c> as base64, or null when none
        /// is staged: handed on as it is, for the agent to check. A server that stages none has nothing
        /// installed from it by an agent of 0.6.8 or later.
        /// </summary>
        [HttpGet("version")]
        [AllowAnonymous]
        public IActionResult GetVersion()
        {
            if (string.IsNullOrEmpty(_environment.WebRootPath))
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Agent binary not staged.");

            var exePath = Path.Combine(_environment.WebRootPath, "agent", AgentInstallerBundle.ExeName);

            // Read + hash in one open call — no separate File.Exists to avoid TOCTOU.
            string sha256;
            try
            {
                sha256 = ComputeSha256Hex(exePath);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Agent binary not staged.");
            }

            var version = ReadStagedVersion(_environment.WebRootPath);
            var signature = ReleaseSignature.ReadSignature(exePath);

            return Ok(new
            {
                version,
                sha256,
                signature = signature is null ? null : Convert.ToBase64String(signature),
            });
        }


        /// <summary>
        /// Serve the staged agent binary for a manual <c>hsm-agent.exe --update</c> (#2026). Requires a
        /// valid product access key in the <c>Key</c> request header — the agent sends the same key it
        /// uses for sensor data.
        /// <c>X-Agent-Sha256</c> on the response is informational: a hash read off the response that
        /// carries the binary proves nothing about it, so <c>--update</c> verifies the download against
        /// the manifest's <c>sha256</c> (<see cref="GetVersion"/>) alone.
        /// </summary>
        [HttpGet("exe")]
        [AllowAnonymous]
        public IActionResult GetExe()
        {
            // Validate the Key header — same GUID-based access-key the agent sends for sensor data.
            var keyHeader = Request.Headers["Key"].ToString();
            if (!Guid.TryParse(keyHeader, out var keyGuid) || !_cache.TryGetKey(keyGuid, out _, out _))
                return Unauthorized("A valid product access key is required in the 'Key' header.");

            if (string.IsNullOrEmpty(_environment.WebRootPath))
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Agent binary not staged.");

            var exePath = Path.Combine(_environment.WebRootPath, "agent", AgentInstallerBundle.ExeName);

            string sha256;
            try
            {
                sha256 = ComputeSha256Hex(exePath);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException)
            {
                return StatusCode(StatusCodes.Status503ServiceUnavailable, "Agent binary not staged.");
            }

            Response.Headers["X-Agent-Sha256"] = sha256;
            return PhysicalFile(exePath, "application/octet-stream", AgentInstallerBundle.ExeName);
        }


        private static string Sanitize(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return "product";

            var sanitized = name.Trim();
            foreach (var invalid in Path.GetInvalidFileNameChars())
                sanitized = sanitized.Replace(invalid, '_');

            return sanitized.Replace(' ', '_');
        }

        private static string ComputeSha256Hex(string filePath)
        {
            using var sha256 = SHA256.Create();
            using var stream = System.IO.File.OpenRead(filePath);
            var hash = sha256.ComputeHash(stream);
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        /// Read `wwwroot/agent/version.txt` (one-line version string staged by CI). Falls back to
        /// "0.0.0" so the manifest stays valid even when the version file was not staged yet.
        private static string ReadStagedVersion(string webRootPath)
        {
            var versionPath = Path.Combine(webRootPath, "agent", "version.txt");
            try
            {
                var text = System.IO.File.ReadAllText(versionPath).Trim();
                return string.IsNullOrEmpty(text) ? "0.0.0" : text;
            }
            catch
            {
                return "0.0.0";
            }
        }
    }
}
