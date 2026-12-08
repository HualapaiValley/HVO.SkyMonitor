using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Configuration;
using HVO.SkyMonitor.Processing.SpaceWeather;

namespace HVO.SkyMonitor.CameraAgent.Common.Options;

/// <summary>Optional local SWPC acquisition. Provider policy and retention are fixed in code.</summary>
public sealed class SpaceWeatherOptions : IValidatableObject
{
    /// <summary>The configuration section for this feature.</summary>
    public const string SectionName = "CameraAgent:SpaceWeather";

    /// <summary>Permits requests; disabled by default while durable facts remain readable.</summary>
    public bool Enabled { get; init; }

    /// <summary>The distinct approved core products; OVATION is not representable.</summary>
    public IReadOnlyList<SwpcProduct> Products { get => products; init => products = value; }

    private IReadOnlyList<SwpcProduct> products = Enum.GetValues<SwpcProduct>();

    /// <summary>
    /// Replaces the default product set when configuration explicitly supplies Products. The ordinary
    /// collection binder appends defaults and can silently ignore invalid enum tokens. A fresh strict
    /// bind of this field preserves exact configured membership and rejects unknown names such as Ovation.
    /// This runs before nested option validation and changes no other option's binding behavior.
    /// </summary>
    internal void BindProducts(IConfiguration configuration, Func<IConfigurationProvider, bool>? isOperatorSettings)
        => products = ReadConfiguredProducts(configuration, isOperatorSettings);

    /// <summary>
    /// The operator file replaces any lower-priority product list. With no operator selection, the usual
    /// configuration binding applies. Higher-priority providers can still override individual entries.
    /// </summary>
    public static SwpcProduct[] ReadConfiguredProducts(IConfiguration configuration,
        Func<IConfigurationProvider, bool>? isOperatorSettings = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        const string key = SectionName + ":" + nameof(Products);
        if (isOperatorSettings is not null && configuration is IConfigurationRoot root)
        {
            var providers = root.Providers.SkipWhile(provider => !isOperatorSettings(provider)).ToArray();
            if (providers.FirstOrDefault() is { } file &&
                (file.TryGet(key, out _) || file.GetChildKeys([], key).Any()))
            {
                var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
                foreach (var provider in providers)
                {
                    if (provider.TryGet(key, out var rootValue))
                        values[key] = rootValue;
                    foreach (var child in provider.GetChildKeys([], key))
                    {
                        var path = key + ":" + child;
                        if (provider.TryGet(path, out var value))
                            values[path] = value;
                    }
                }
                using var selected = new ConfigurationManager();
                selected.AddInMemoryCollection(values);
                return Bind(selected.GetSection(key));
            }
        }

        var section = configuration.GetSection(key);
        return section.Exists() || configuration.GetSection(SectionName).GetChildren()
            .Any(static child => string.Equals(child.Key, nameof(Products), StringComparison.OrdinalIgnoreCase))
            ? Bind(section)
            : Enum.GetValues<SwpcProduct>();

        static SwpcProduct[] Bind(IConfigurationSection section)
        {
            if (section.Value is not null)
                throw new InvalidOperationException("SpaceWeather products must be configured as a list.");

            return section.Get<SwpcProduct[]>(static binder => binder.ErrorOnUnknownConfiguration = true) ?? [];
        }
    }

    /// <inheritdoc />
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (Products is null || Products.Count == 0 || Products.Distinct().Count() != Products.Count ||
            Products.Any(static product => !Enum.IsDefined(product)))
            yield return new ValidationResult("SpaceWeather products must be nonempty, distinct approved products.", [nameof(Products)]);
    }
}
