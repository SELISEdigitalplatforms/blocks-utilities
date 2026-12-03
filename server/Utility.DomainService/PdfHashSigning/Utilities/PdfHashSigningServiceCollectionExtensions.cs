using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Utility.DomainService.PdfHashSigning.Certificates;

namespace Utility.DomainService.PdfHashSigning.Utilities
{
    public static class PdfHashSigningServiceCollectionExtensions
    {
        /// <summary>
        /// The certificate side of PDF hash signing: options, the chain store and the signer
        /// store. Worker-only, as these hold key material; the Api only records and queues.
        /// Needs an <c>IKeyVaultSecretGateway</c> registered by the host.
        /// </summary>
        public static IServiceCollection RegisterPdfHashSigningCertificates(
            this IServiceCollection services,
            IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);

            services.Configure<PdfHashSigningOptions>(configuration.GetSection(PdfHashSigningOptions.SectionName));
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<IChainStore, KeyVaultChainStore>();
            services.TryAddSingleton<ISignerCertificateStore, KeyVaultSignerCertificateStore>();
            return services;
        }
    }
}
