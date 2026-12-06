using Blocks.Genesis;
using Utility.DomainService.PdfHashSigning.Events;

namespace Worker.Consumers.PdfHashSigning
{
    public static class PdfHashSigningConsumerRegistration
    {
        public static IServiceCollection RegisterPdfHashSigningConsumers(this IServiceCollection services)
        {
            services.AddSingleton<IConsumer<SignPdfHashesEvent>, SignPdfHashesConsumer>();
            return services;
        }
    }
}
