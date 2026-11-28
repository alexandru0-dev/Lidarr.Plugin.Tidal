using System;
using System.IO;
using NLog;
using NzbDrone.Common.Cache;
using NzbDrone.Common.EnvironmentInfo;
using NzbDrone.Common.Extensions;
using NzbDrone.Common.Http;
using NzbDrone.Core.Configuration;
using NzbDrone.Core.Download.Clients.Tidal;
using NzbDrone.Core.Parser;
using NzbDrone.Plugin.Tidal;

namespace NzbDrone.Core.Indexers.Tidal
{
    public class Tidal : HttpIndexerBase<TidalIndexerSettings>
    {
        public override string Name => "Tidal";
        public override string Protocol => nameof(TidalDownloadProtocol);
        public override bool SupportsRss => false;
        public override bool SupportsSearch => true;
        public override int PageSize => 100;
        public override TimeSpan RateLimit => TimeSpan.FromMilliseconds(Settings?.RateLimitMs ?? 500);

        private readonly ITidalProxy _tidalProxy;

        public Tidal(ITidalProxy tidalProxy,
            IAppFolderInfo appFolderInfo,
            IHttpClient httpClient,
            IIndexerStatusService indexerStatusService,
            IConfigService configService,
            IParsingService parsingService,
            Logger logger)
            : base(httpClient, indexerStatusService, configService, parsingService, logger)
        {
            _tidalProxy = tidalProxy;

            var defaultConfigPath = Path.Combine(appFolderInfo.GetAppDataPath(), "tidal");
            TidalAPI.DefaultConfigPath = defaultConfigPath;
            TidalAPI.Initialize(defaultConfigPath, httpClient, logger);
        }

        public override IIndexerRequestGenerator GetRequestGenerator()
        {
            var configPath = string.IsNullOrWhiteSpace(Settings.ConfigPath)
                ? TidalAPI.DefaultConfigPath
                : Settings.ConfigPath;

            if (!string.IsNullOrEmpty(configPath))
            {
                TidalAPI.Initialize(configPath, _httpClient, _logger);
                try
                {
                    var loginTask = TidalAPI.Instance.Client.Login(Settings.RedirectUrl);
                    loginTask.Wait();

                    // the url was submitted to the api so it likely cannot be reused
                    TidalAPI.Instance.Client.RegeneratePkceCodes();

                    var success = loginTask.Result;
                    if (!success)
                    {
                        return null;
                    }
                }
                catch (Exception ex)
                {
                    _logger.Error($"Tidal login failed:\n{ex}");
                }
            }
            else
                return null;

            return new TidalRequestGenerator()
            {
                Settings = Settings,
                Logger = _logger
            };
        }

        public override IParseIndexerResponse GetParser()
        {
            return new TidalParser()
            {
                Settings = Settings
            };
        }

        protected override bool IsFullPage(System.Collections.Generic.IList<NzbDrone.Core.Parser.Model.ReleaseInfo> page)
        {
            return TidalParser.HasMorePages;
        }
    }
}
