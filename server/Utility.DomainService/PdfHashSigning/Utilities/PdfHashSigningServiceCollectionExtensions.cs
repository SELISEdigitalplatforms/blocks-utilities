using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Utility.DomainService.PdfHashSigning.Certificates;
using Utility.DomainService.PdfHashSigning.Signing;

namespace Utility.DomainService.PdfHashSigning.Utilities
{
    public static class PdfHashSigningServiceCollectionExtensions
    {
        /// <summary>
        /// The signing side of PDF hash signing: options, the chain and signer stores, the CMS
        /// signer and the timestamp client. Worker-only, as these hold key material; the Api only
        /// records and queues. Needs an <c>IKeyVaultSecretGateway</c> registered by the host.
        /// </summary>
        public static IServiceCollection RegisterPdfHashSigningWorkerServices(
            this IServiceCollection services,
            IConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configuration);

            services.Configure<PdfHashSigningOptions>(configuration.GetSection(PdfHashSigningOptions.SectionName));
            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<IChainStore, KeyVaultChainStore>();
            services.TryAddSingleton<ISignerCertificateStore, KeyVaultSignerCertificateStore>();
            services.AddHttpClient(Rfc3161TimestampClient.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(30));
            services.TryAddSingleton<ITimestampClient, Rfc3161TimestampClient>();
            services.TryAddSingleton<ICadesHashSigner, CadesHashSigner>();
            return services;
        }
    }
}
