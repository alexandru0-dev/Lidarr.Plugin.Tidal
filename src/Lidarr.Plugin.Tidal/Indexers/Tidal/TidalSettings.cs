using FluentValidation;
using NzbDrone.Core.Annotations;
using NzbDrone.Core.Validation;
using NzbDrone.Core.Validation.Paths;
using NzbDrone.Plugin.Tidal;

namespace NzbDrone.Core.Indexers.Tidal
{
    public class TidalIndexerSettingsValidator : AbstractValidator<TidalIndexerSettings>
    {
        public TidalIndexerSettingsValidator()
        {
            RuleFor(x => x.ConfigPath).IsValidPath();
            RuleFor(x => x.RateLimitMs).GreaterThanOrEqualTo(0);
            RuleFor(x => x.MaxArtistAlbumPages).InclusiveBetween(1, 10);
        }
    }

    public class TidalIndexerSettings : IIndexerSettings
    {
        private static readonly TidalIndexerSettingsValidator Validator = new TidalIndexerSettingsValidator();

        [FieldDefinition(0, Label = "Tidal URL", HelpText = "Use this to sign into Tidal.")]
        public string TidalUrl { get => TidalAPI.Instance?.Client?.GetPkceLoginUrl() ?? ""; set { } }

        [FieldDefinition(0, Label = "Redirect Url", Type = FieldType.Textbox)]
        public string RedirectUrl { get; set; } = "";

        [FieldDefinition(1, Label = "Config Path", Type = FieldType.Path, HelpText = "Directory where your account's session is stored so it can be reloaded later. Defaults to Lidarr's app data folder.")]
        public string ConfigPath { get; set; } = TidalAPI.DefaultConfigPath;

        [FieldDefinition(2, Type = FieldType.Select, SelectOptions = typeof(TidalSearchStrategy), Label = "Search Strategy", HelpText = "How aggressively to search Tidal. Fast minimizes API calls and is suitable for most use cases. Comprehensive is very noisy and potentially very slow.")]
        public int SearchStrategy { get; set; } = 0;

        [FieldDefinition(3, Type = FieldType.Number, Label = "Early Download Limit", Unit = "days", HelpText = "Time before release date Lidarr will download from this indexer, empty is no limit", Advanced = true)]
        public int? EarlyReleaseLimit { get; set; }

        [FieldDefinition(4, Type = FieldType.Checkbox, Label = "Exclude MQA", HelpText = "Skip LOSSLESS releases that Tidal still tags as MQA in its API metadata. Releases tagged as MQA otherwise include [MQA] in the release title for Release Profiles.", Advanced = true)]
        public bool ExcludeMqa { get; set; } = false;

        [FieldDefinition(5, Type = FieldType.Number, Label = "Rate Limit", Unit = "ms", HelpText = "Minimum delay between Tidal API requests in milliseconds.", Advanced = true)]
        public int RateLimitMs { get; set; } = 500;

        [FieldDefinition(6, Type = FieldType.Number, Label = "Max Artist Album Pages", HelpText = "Upper limit on pages (100 items each) to fetch per artist discography. Pagination automatically stops early when Tidal has no more items or a match is found.", Advanced = true)]
        public int MaxArtistAlbumPages { get; set; } = 5;

        // this is hardcoded so this doesn't need to exist except that it's required by the interface
        public string BaseUrl { get; set; } = "";

        public NzbDroneValidationResult Validate()
        {
            return new NzbDroneValidationResult(Validator.Validate(this));
        }
    }
}
