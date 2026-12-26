namespace ServiceLib.Services;

public class UpdateService(Config config, Func<bool, string, Task> updateFunc, IWebProxy? requiredProxy = null)
{
    private readonly Config? _config = config;
    private readonly Func<bool, string, Task>? _updateFunc = updateFunc;
    private readonly int _timeout = 30;
    private static readonly string _tag = "UpdateService";

    public async Task CheckUpdateGuiN(bool preRelease)
    {
        var url = string.Empty;
        var fileName = string.Empty;

        DownloadService downloadHandle = new();
        downloadHandle.UpdateCompleted += (sender2, args) =>
        {
            if (!args.Success)
            {
                _ = UpdateFunc(false, args.Msg);
            }
        };
        downloadHandle.Error += (sender2, args) =>
        {
            _ = UpdateFunc(false, args.GetException().Message);
        };

        await UpdateFunc(false, string.Format(ResUI.MsgStartUpdating, Global.AppName));
        var result = await CheckUpdateAsync(downloadHandle, ECoreType.v2rayN, preRelease);
        if (result.Success)
        {
            await UpdateFunc(false, string.Format(ResUI.MsgParsingSuccessfully, Global.AppName));
            await UpdateFunc(false, result.Msg);

            url = result.Url.ToString();
            fileName = Utils.GetTempPath(Utils.GetGuid() + ".zip");
            if (await downloadHandle.DownloadFileWithResultAsync(url, fileName, true, _timeout))
            {
                var checksum = await downloadHandle.TryDownloadString(url + ".sha256", true, Global.AppName);
                if (!AppUpdateIntegrity.Verify(fileName, checksum))
                {
                    await UpdateFunc(false, "软件更新包 SHA-256 校验失败或缺少校验文件，已停止安装。");
                    return;
                }
                await UpdateFunc(false, ResUI.MsgDownloadV2rayCoreSuccessfully);
                await UpdateFunc(true, fileName);
            }
        }
        else
        {
            await UpdateFunc(false, result.Msg);
        }
    }

    public Task CheckUpdateCore(ECoreType type, bool preRelease)
        => CheckUpdateCore(type, preRelease, CancellationToken.None);

    public async Task<bool> CheckUpdateCore(ECoreType type, bool preRelease, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DownloadService downloadHandle = new() { RequiredProxy = requiredProxy };
        var displayName = type == ECoreType.v2rayN ? Global.AppName : type.ToString();
        AppEvents.UpdateStatusChanged.Publish(new(type, UpdateStage.Checking));
        await UpdateFunc(false, string.Format(ResUI.MsgStartUpdating, displayName));
        var result = await CheckUpdateAsync(downloadHandle, type, preRelease, cancellationToken).WaitAsync(cancellationToken);
        if (result.Success)
        {
            var version = result.Version?.ToVersionString();
            AppEvents.UpdateStatusChanged.Publish(new(type, UpdateStage.Available, version));
            downloadHandle.ProgressChanged += (_, progress) => AppEvents.UpdateStatusChanged.Publish(
                new(type, UpdateStage.Downloading, version, progress.Percentage, progress.BytesReceived, progress.TotalBytes));
            downloadHandle.UpdateCompleted += (_, args) =>
            {
                if (!args.Success) _ = UpdateFunc(false, args.Msg);
            };
            downloadHandle.Error += (_, args) =>
            {
                AppEvents.UpdateStatusChanged.Publish(new(type, UpdateStage.Failed, version, Error: args.GetException().Message));
                _ = UpdateFunc(false, args.GetException().Message);
            };
            await UpdateFunc(false, string.Format(ResUI.MsgParsingSuccessfully, displayName));
            await UpdateFunc(false, result.Msg);

            var url = result.Url.ToString();
            var path = new Uri(url).AbsolutePath;
            var ext = path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ? ".tar.gz" : Path.GetExtension(path);
            var fileName = Utils.GetTempPath(Utils.GetGuid() + ext);
            AppEvents.UpdateStatusChanged.Publish(new(type, UpdateStage.Downloading, version));
            var completed = false;
            try
            {
                await downloadHandle.DownloadFileWithProgressAsync(url, fileName, true,
                    new InlineProgress<DownloadProgressSnapshot>(progress => AppEvents.UpdateStatusChanged.Publish(
                        new(type, UpdateStage.Downloading, version, progress.Percentage, progress.BytesReceived, progress.TotalBytes))),
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                AppEvents.UpdateStatusChanged.Publish(new(type, UpdateStage.Ready, version, PackagePath: fileName));
                await UpdateFunc(false, ResUI.MsgDownloadV2rayCoreSuccessfully);
                await UpdateFunc(false, ResUI.MsgUnpacking);
                await UpdateFunc(true, fileName);
                completed = true;
                return true;
            }
            catch (OperationCanceledException)
            {
                AppEvents.UpdateStatusChanged.Publish(new(type, UpdateStage.Cancelled, version));
                throw;
            }
            catch (Exception ex)
            {
                AppEvents.UpdateStatusChanged.Publish(new(type, UpdateStage.Failed, version, Error: ex.Message));
                await UpdateFunc(false, ex.Message);
                return false;
            }
            finally
            {
                if (!completed && File.Exists(fileName))
                {
                    try { File.Delete(fileName); } catch (IOException) { }
                }
            }
        }
        else
        {
            AppEvents.UpdateStatusChanged.Publish(new(type,
                result.IsUpToDate ? UpdateStage.UpToDate : UpdateStage.Failed, Error: result.IsUpToDate ? null : result.Msg));
            if (!result.Msg.IsNullOrEmpty())
            {
                await UpdateFunc(false, result.Msg);
            }
            return result.IsUpToDate;
        }
    }

    public async Task<UpdateResult> CheckHasUpdateOnly(ECoreType type, bool preRelease)
    {
        if (!CoreInfoManager.Instance.IsCheckUpdateSupported(type))
        {
            return new UpdateResult(false, ResUI.MsgNotSupport);
        }

        var downloadHandle = new DownloadService();
        var checkPreRelease = CoreInfoManager.Instance.GetCheckPreRelease(type, preRelease);
        if (type != ECoreType.v2rayN) AppEvents.UpdateStatusChanged.Publish(new(type, UpdateStage.Checking));
        var result = await CheckUpdateAsync(downloadHandle, type, checkPreRelease);
        if (type != ECoreType.v2rayN)
            AppEvents.UpdateStatusChanged.Publish(new(type, result.Success ? UpdateStage.Available
                : result.IsUpToDate ? UpdateStage.UpToDate : UpdateStage.Failed,
                result.Version?.ToVersionString(), Error: result.Success || result.IsUpToDate ? null : result.Msg));
        return result;
    }

    public async Task<List<string>> CheckHasUpdateOnlyAll(bool preRelease, bool includeAppUpdates = true)
    {
        var msgs = new List<string>();
        foreach (var type in CoreInfoManager.Instance.GetCheckUpdateCoreTypes())
        {
            if (!includeAppUpdates && type == ECoreType.v2rayN) continue;
            if (!(_config.CheckUpdateItem.SelectedCoreTypes?.Contains(type.ToString()) ?? true))
            {
                continue;
            }

            var result = await CheckHasUpdateOnly(type, preRelease);
            if (result.Success && result.Version != null)
            {
                var msg = string.Format(ResUI.MsgCheckUpdateHasNewVersion, type, result.Version);
                msgs.Add(msg);
                AppManager.Instance.SetLastCheckUpdateResult(type, msg);
            }
            else
            {
                AppManager.Instance.SetLastCheckUpdateResult(type, result.Msg);
            }
        }
        return msgs;
    }

    public async Task UpdateGeoFileAll()
    {
        await UpdateGeoFiles();
        await UpdateOtherFiles();
        await UpdateSrsFileAll();
        await UpdateFunc(true, string.Format(ResUI.MsgDownloadGeoFileSuccessfully, "geo"));
    }

    #region CheckUpdate private

    private async Task<UpdateResult> CheckUpdateAsync(DownloadService downloadHandle, ECoreType type, bool preRelease,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await GetRemoteVersion(downloadHandle, type, preRelease, cancellationToken);
            if (!result.Success || result.Version is null)
            {
                if (type == ECoreType.v2rayN && result.Msg.IsNullOrEmpty())
                    result.Msg = "更新仓库不可访问或尚未发布版本；私有仓库不支持匿名更新。";
                return result;
            }
            return await ParseDownloadUrl(type, result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            Logging.SaveLog(_tag, ex);
            await UpdateFunc(false, ex.Message);
            return new UpdateResult(false, ex.Message);
        }
    }

    private async Task<UpdateResult> GetRemoteVersion(DownloadService downloadHandle, ECoreType type, bool preRelease,
        CancellationToken cancellationToken)
    {
        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(type);
        if (type == ECoreType.v2rayN)
        {
            var assetName = Utils.IsWindows() ? RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "freedom-windows-64.zip",
                Architecture.Arm64 => "freedom-windows-arm64.zip",
                _ => null,
            } : null;
            return await GetAppReleaseAsync(preRelease, assetName,
                url => downloadHandle.TryDownloadString(url, true, Global.AppName));
        }
        var tagName = string.Empty;
        if (preRelease)
        {
            var url = coreInfo?.ReleaseApiUrl;
            var result = requiredProxy is null
                ? await downloadHandle.TryDownloadString(url, true, Global.AppName)
                : await downloadHandle.DownloadUpdateMetadataAsync(url!, cancellationToken);
            if (result.IsNullOrEmpty())
            {
                return new UpdateResult(false, "");
            }

            var gitHubReleases = JsonUtils.Deserialize<List<GitHubRelease>>(result);
            var gitHubRelease = preRelease ? gitHubReleases?.FirstOrDefault() : gitHubReleases?.FirstOrDefault(r => r.Prerelease == false);
            tagName = gitHubRelease?.TagName;
            //var body = gitHubRelease?.Body;
        }
        else
        {
            var url = $"{coreInfo.Url?.TrimEnd('/')}/latest";
            var lastUrl = await downloadHandle.UrlRedirectAsync(url, true, cancellationToken);
            if (lastUrl == null)
            {
                return new UpdateResult(false, "");
            }

            tagName = lastUrl?.Split("/tag/").LastOrDefault();
        }
        var version = new SemanticVersion(tagName);
        if (tagName.IsNullOrEmpty() || (type == ECoreType.v2rayN && version == new SemanticVersion(0, 0, 0)))
            return new UpdateResult(false, "未获取到有效的发布版本，请确认仓库有可访问的 Release。");
        return new UpdateResult(true, version);
    }

    private static async Task<UpdateResult> GetAppReleaseAsync(bool preRelease, string? assetName,
        Func<string, Task<string?>> downloadMetadata)
    {
        if (assetName is not ("freedom-windows-64.zip" or "freedom-windows-arm64.zip"))
            return new UpdateResult(false, "App updates are not supported for this platform or package.");

        var repository = Global.CoreUrls[ECoreType.v2rayN];
        var releasesUrl = $"{Global.GithubApiUrl}/{repository}/releases";
        var json = await downloadMetadata(preRelease ? releasesUrl : releasesUrl + "/latest");
        if (string.IsNullOrWhiteSpace(json))
            return new UpdateResult(false, "The app release metadata is unavailable.");

        var release = preRelease
            ? JsonUtils.Deserialize<List<GitHubRelease>>(json)?.FirstOrDefault(item => item != null && !item.Draft)
            : JsonUtils.Deserialize<GitHubRelease>(json);
        if (release == null || release.Draft || (!preRelease && release.Prerelease)
            || string.IsNullOrEmpty(release.TagName)
            || !Regex.IsMatch(release.TagName, @"\Av[0-9]+\.[0-9]+\.[0-9]+\z"))
            return new UpdateResult(false, "The app release metadata does not contain a valid published version.");

        var version = new SemanticVersion(release.TagName);
        if (version == new SemanticVersion(0, 0, 0) || !System.Version.TryParse(version.ToVersionString(), out _))
            return new UpdateResult(false, "The app release version is invalid.");

        // Select the package and body from this exact response, never from another release.
        var expectedUrl = $"{Global.GithubUrl}/{repository}/releases/download/{release.TagName}/{assetName}";
        var assets = release.Assets?.Where(asset => asset != null && asset.Name == assetName).ToList();
        if (assets?.Count != 1 || assets[0].BrowserDownloadUrl != expectedUrl)
            return new UpdateResult(false, "The app release does not contain the matching branded package.");

        return new AppUpdateCheckResult(new AppUpdateRelease(version.ToVersionString(), expectedUrl, release.Body));
    }

    private async Task<SemanticVersion> GetCoreVersion(ECoreType type)
    {
        try
        {
            var coreInfo = CoreInfoManager.Instance.GetCoreInfo(type);
            var filePath = string.Empty;
            foreach (var name in coreInfo.CoreExes)
            {
                var vName = Utils.GetBinPath(Utils.GetExeName(name), coreInfo.CoreType.ToString());
                if (File.Exists(vName))
                {
                    filePath = vName;
                    break;
                }
            }

            if (!File.Exists(filePath))
            {
                var msg = string.Format(ResUI.NotFoundCore, @"", "", "");
                //ShowMsg(true, msg);
                return new SemanticVersion("");
            }

            var result = await Utils.GetCliWrapOutput(filePath, coreInfo.VersionArg);
            var echo = result ?? "";
            var version = string.Empty;
            switch (type)
            {
                case ECoreType.v2fly:
                case ECoreType.Xray:
                case ECoreType.v2fly_v5:
                    version = Regex.Match(echo, $"{coreInfo.Match} ([0-9.]+) \\(").Groups[1].Value;
                    break;

                case ECoreType.mihomo:
                    version = Regex.Match(echo, $"v[0-9.]+").Groups[0].Value;
                    break;

                case ECoreType.sing_box:
                    version = Regex.Match(echo, $"([0-9.]+)").Groups[1].Value;
                    break;
            }
            return new SemanticVersion(version);
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            await UpdateFunc(false, ex.Message);
            return new SemanticVersion("");
        }
    }

    private async Task<UpdateResult> ParseDownloadUrl(ECoreType type, UpdateResult result)
    {
        try
        {
            var version = result.Version ?? new SemanticVersion(0, 0, 0);
            var coreInfo = CoreInfoManager.Instance.GetCoreInfo(type);
            var coreUrl = type == ECoreType.v2rayN ? string.Empty : await GetUrlFromCore(coreInfo) ?? string.Empty;
            SemanticVersion curVersion;
            string message;
            string? url;
            switch (type)
            {
                case ECoreType.v2fly:
                case ECoreType.Xray:
                case ECoreType.v2fly_v5:
                    {
                        curVersion = await GetCoreVersion(type);
                        message = string.Format(ResUI.IsLatestCore, type, curVersion.ToVersionString("v"));
                        url = string.Format(coreUrl, version.ToVersionString("v"));
                        break;
                    }
                case ECoreType.mihomo:
                    {
                        curVersion = await GetCoreVersion(type);
                        message = string.Format(ResUI.IsLatestCore, type, curVersion);
                        url = string.Format(coreUrl, version.ToVersionString("v"));
                        break;
                    }
                case ECoreType.sing_box:
                    {
                        curVersion = await GetCoreVersion(type);
                        message = string.Format(ResUI.IsLatestCore, type, curVersion.ToVersionString("v"));
                        url = string.Format(coreUrl, version.ToVersionString("v"), version);
                        break;
                    }
                case ECoreType.v2rayN:
                    {
                        curVersion = new SemanticVersion(Utils.GetVersionInfo());
                        message = string.Format(ResUI.IsLatestN, Global.AppName, curVersion);
                        url = result.Url;
                        break;
                    }
                default:
                    throw new ArgumentException("Type");
            }

            if (curVersion >= version && version != new SemanticVersion(0, 0, 0))
            {
                result.Success = false;
                result.Msg = message;
                result.IsUpToDate = true;
                return result;
            }

            result.Url = url;
            return result;
        }
        catch (Exception ex)
        {
            Logging.SaveLog(_tag, ex);
            await UpdateFunc(false, ex.Message);
            return new UpdateResult(false, ex.Message);
        }
    }

    private async Task<string?> GetUrlFromCore(CoreInfo? coreInfo)
    {
        if (Utils.IsWindows())
        {
            var url = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => coreInfo?.DownloadUrlWinArm64,
                Architecture.X64 => coreInfo?.DownloadUrlWin64,
                _ => null,
            };

            if (coreInfo?.CoreType != ECoreType.v2rayN)
            {
                return url;
            }

            //Check for avalonia desktop windows version
            if (File.Exists(Path.Combine(Utils.GetBaseDirectory(), "libHarfBuzzSharp.dll")))
            {
                return url?.Replace(".zip", "-desktop.zip");
            }

            return url;
        }
        else if (Utils.IsLinux())
        {
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => coreInfo?.DownloadUrlLinuxArm64,
                Architecture.RiscV64 => coreInfo?.DownloadUrlLinuxRiscV64,
                Architecture.LoongArch64 => coreInfo?.DownloadUrlLinuxLoong64,
                Architecture.X64 => coreInfo?.DownloadUrlLinux64,
                _ => null,
            };
        }
        else if (Utils.IsMacOS())
        {
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => coreInfo?.DownloadUrlOSXArm64,
                Architecture.X64 => coreInfo?.DownloadUrlOSX64,
                _ => null,
            };
        }
        return await Task.FromResult("");
    }

    #endregion CheckUpdate private

    #region Geo private

    private async Task UpdateGeoFiles()
    {
        var geoUrl = string.IsNullOrEmpty(_config?.ConstItem.GeoSourceUrl)
            ? Global.GeoUrl
            : _config.ConstItem.GeoSourceUrl;

        List<string> files = ["geosite", "geoip"];
        foreach (var geoName in files)
        {
            var fileName = $"{geoName}.dat";
            var targetPath = Utils.GetBinPath($"{fileName}");
            var url = string.Format(geoUrl, geoName);

            await DownloadGeoFile(url, fileName, targetPath);
        }
    }

    private async Task UpdateOtherFiles()
    {
        //If it is not in China area, no update is required
        if (_config.ConstItem.GeoSourceUrl.IsNotEmpty())
        {
            return;
        }

        foreach (var url in Global.OtherGeoUrls)
        {
            var fileName = Path.GetFileName(url);
            var targetPath = Utils.GetBinPath($"{fileName}");

            await DownloadGeoFile(url, fileName, targetPath);
        }
    }

    private async Task UpdateSrsFileAll()
    {
        var geoipFiles = new List<string>();
        var geoSiteFiles = new List<string>();

        // Collect from routing rules
        var routingItems = await AppManager.Instance.RoutingItems();
        foreach (var routing in routingItems)
        {
            var rules = JsonUtils.Deserialize<List<RulesItem>>(routing.RuleSet);
            foreach (var item in rules ?? [])
            {
                AddPrefixedItems(item.Ip, Global.GeoIPPrefix, geoipFiles);
                AddPrefixedItems(item.Domain, Global.GeoSitePrefix, geoSiteFiles);
            }
        }

        // Collect from DNS configuration
        var dnsItem = await AppManager.Instance.GetDNSItem(ECoreType.sing_box);
        if (dnsItem != null)
        {
            ExtractDnsRuleSets(dnsItem.NormalDNS, geoipFiles, geoSiteFiles);
            ExtractDnsRuleSets(dnsItem.TunDNS, geoipFiles, geoSiteFiles);
        }

        // Append default items
        geoSiteFiles.AddRange(["google", "cn", "geolocation-cn", "category-ads-all"]);

        // Download files
        var path = Utils.GetBinPath("srss");
        if (!Directory.Exists(path))
        {
            Directory.CreateDirectory(path);
        }

        foreach (var item in geoipFiles.Distinct())
        {
            await UpdateSrsFile("geoip", item);
        }

        foreach (var item in geoSiteFiles.Distinct())
        {
            await UpdateSrsFile("geosite", item);
        }
    }

    private void AddPrefixedItems(List<string>? items, string prefix, List<string> output)
    {
        if (items == null)
        {
            return;
        }

        foreach (var item in items)
        {
            if (item.StartsWith(prefix))
            {
                output.Add(item.Substring(prefix.Length));
            }
        }
    }

    private void ExtractDnsRuleSets(string? dnsJson, List<string> geoipFiles, List<string> geoSiteFiles)
    {
        if (string.IsNullOrEmpty(dnsJson))
        {
            return;
        }

        try
        {
            var dns = JsonUtils.Deserialize<Dns4Sbox>(dnsJson);
            if (dns?.rules != null)
            {
                foreach (var rule in dns.rules)
                {
                    ExtractSrsRuleSets(rule, geoipFiles, geoSiteFiles);
                }
            }
        }
        catch { }
    }

    private void ExtractSrsRuleSets(Rule4Sbox? rule, List<string> geoipFiles, List<string> geoSiteFiles)
    {
        if (rule == null)
        {
            return;
        }

        AddPrefixedItems(rule.rule_set, "geosite-", geoSiteFiles);
        AddPrefixedItems(rule.rule_set, "geoip-", geoipFiles);

        // Handle nested rules recursively
        if (rule.rules != null)
        {
            foreach (var nestedRule in rule.rules)
            {
                ExtractSrsRuleSets(nestedRule, geoipFiles, geoSiteFiles);
            }
        }
    }

    private async Task UpdateSrsFile(string type, string srsName)
    {
        var srsUrl = string.IsNullOrEmpty(_config.ConstItem.SrsSourceUrl)
                        ? Global.SingboxRulesetUrl
                        : _config.ConstItem.SrsSourceUrl;

        var fileName = $"{type}-{srsName}.srs";
        var targetPath = Path.Combine(Utils.GetBinPath("srss"), fileName);
        var url = string.Format(srsUrl, type, $"{type}-{srsName}", srsName);

        await DownloadGeoFile(url, fileName, targetPath);
    }

    private async Task DownloadGeoFile(string url, string fileName, string targetPath)
    {
        var tmpFileName = Utils.GetTempPath(Utils.GetGuid());

        DownloadService downloadHandle = new();
        downloadHandle.UpdateCompleted += (sender2, args) =>
        {
            if (args.Success)
            {
                _ = UpdateFunc(false, string.Format(ResUI.MsgDownloadGeoFileSuccessfully, fileName));

                try
                {
                    if (File.Exists(tmpFileName))
                    {
                        File.Copy(tmpFileName, targetPath, true);

                        File.Delete(tmpFileName);
                        //await    UpdateFunc(true, "");
                    }
                }
                catch (Exception ex)
                {
                    _ = UpdateFunc(false, ex.Message);
                }
            }
            else
            {
                _ = UpdateFunc(false, args.Msg);
            }
        };
        downloadHandle.Error += (sender2, args) =>
        {
            _ = UpdateFunc(false, args.GetException().Message);
        };

        await downloadHandle.DownloadFileAsync(url, tmpFileName, true, _timeout);
    }

    #endregion Geo private

    private async Task UpdateFunc(bool notify, string msg)
    {
        await _updateFunc?.Invoke(notify, msg);
    }
}
