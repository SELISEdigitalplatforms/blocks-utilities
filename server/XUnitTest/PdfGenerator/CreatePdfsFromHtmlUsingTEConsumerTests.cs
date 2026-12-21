using System.Net;
using DomainService.Storage;
using Microsoft.Extensions.Logging;
using Moq;
using StorageDriver;
using Utility.DomainService.PdfGenerator;
using Utility.DomainService.PdfGenerator.Events;
using Utility.DomainService.PdfGenerator.service;
using Utility.DomainService.TemplateEngine.service;
using Worker.Consumers.PdfGenerator;

namespace XUnitTest.PdfGenerator
{
    public class CreatePdfsFromHtmlUsingTEConsumerTests
    {
        private sealed class TestableConsumer : CreatePdfsFromHtmlUsingTEConsumer
        {
            public TestableConsumer(PdfStorageHelper storageHelper)
                : base(
                    Mock.Of<ILogger<CreatePdfsFromHtmlUsingTEConsumer>>(),
                    storageHelper,
                    Mock.Of<IPdfEngineProvider>(),
                    Mock.Of<IPdfGeneratorRepository>(),
                    Mock.Of<IPdfGeneratorNotificationService>(),
                    new TemplateRenderingService(Mock.Of<ILogger<TemplateRenderingService>>()))
            {
            }

            public Task<string?> Generate(CreateFromHtmlUsingTECommand command) =>
                GenerateHtmlFromTemplate(command, "project-1", "project-1");
        }

        // The render used to be queued and its output read back at once, so the HTML was never there.
        // Only the template may be fetched; nothing reads an intermediate rendered_* file.
        [Fact]
        public async Task GenerateHtmlFromTemplate_RendersTheTemplateInProcess()
        {
            var storage = new Mock<IStorageDriverService>();
            storage
                .Setup(x => x.GetUrlForDownloadFileAsync(It.Is<GetFileRequest>(r => r.FileId == "tpl-1")))
                .ReturnsAsync(new FileResponse { Url = "https://storage.example/tpl-1" });

            var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<p>{{ Name }}: {% for s in Signatures %}{{ s.Email }} {% endfor %}</p>")
            });
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));

            var consumer = new TestableConsumer(new PdfStorageHelper(
                Mock.Of<ILogger<PdfStorageHelper>>(), storage.Object, factory.Object));

            var html = await consumer.Generate(new CreateFromHtmlUsingTECommand
            {
                TemplateFileId = "tpl-1",
                MetaDataList =
                [
                    new PdfMetaData { Key = "Name", Value = "Contract" },
                    new PdfMetaData { Key = "Signatures", Value = new[] { new Dictionary<string, object> { ["Email"] = "ada@example.com" } } }
                ]
            });

            Assert.Equal("<p>Contract: ada@example.com </p>", html);
            storage.Verify(x => x.GetUrlForDownloadFileAsync(It.IsAny<GetFileRequest>()), Times.Once);
        }

        [Fact]
        public async Task GenerateHtmlFromTemplate_ReturnsNull_WhenTemplateIsMissing()
        {
            var storage = new Mock<IStorageDriverService>();
            storage
                .Setup(x => x.GetUrlForDownloadFileAsync(It.IsAny<GetFileRequest>()))
                .ReturnsAsync((FileResponse?)null);

            var consumer = new TestableConsumer(new PdfStorageHelper(
                Mock.Of<ILogger<PdfStorageHelper>>(), storage.Object, Mock.Of<IHttpClientFactory>()));

            Assert.Null(await consumer.Generate(new CreateFromHtmlUsingTECommand { TemplateFileId = "missing" }));
        }

        // Template PDFs take their data only from MetaDataList: the template is fetched from
        // storage, rendered in-process, converted and saved. No database read is involved.
        [Fact]
        public async Task Consume_RendersTemplateWithMetadata_ConvertsAndSavesThePdf()
        {
            var flow = new PdfFlow("<h1>Invoice {{ Number }}</h1><p>{{ Customer.Name }}</p>");
            var notifications = new Mock<IPdfGeneratorNotificationService>();
            var consumer = new CreatePdfsFromHtmlUsingTEConsumer(
                Mock.Of<ILogger<CreatePdfsFromHtmlUsingTEConsumer>>(),
                flow.StorageHelper.Object,
                flow.EngineProvider.Object,
                Mock.Of<IPdfGeneratorRepository>(),
                notifications.Object,
                new TemplateRenderingService(Mock.Of<ILogger<TemplateRenderingService>>()));

            await consumer.Consume(new CreatePdfsFromHtmlUsingTEEvent
            {
                MessageCoRelationId = "corr-1",
                ProjectKey = "project-1",
                Engine = 1,
                CreateFromHtmlCommands =
                [
                    new CreateFromHtmlUsingTECommand
                    {
                        TemplateFileId = "tpl-1",
                        OutputPdfFileId = "out-1",
                        OutputPdfFileName = "invoice.pdf",
                        MetaDataList =
                        [
                            new PdfMetaData { Key = "Number", Value = "INV-7" },
                            new PdfMetaData { Key = "Customer", Value = new Dictionary<string, object> { ["Name"] = "Ada <Lovelace>" } }
                        ]
                    }
                ]
            });

            Assert.Equal("<h1>Invoice INV-7</h1><p>Ada &lt;Lovelace&gt;</p>", flow.ConvertedHtml.Single());
            flow.VerifySaved("out-1", "invoice.pdf", "Blocks-PDF-TE-Generated-Files");
            notifications.Verify(x => x.NotifyCreatePdfsFromHtmlUsingTEEvent(true, "corr-1", "project-1"), Times.Once);
        }

        [Fact]
        public async Task BulkConsume_RendersEachTemplateWithItsOwnMetadata()
        {
            var flow = new PdfFlow("<p>{{ Name }}</p>");
            var notifications = new Mock<IPdfGeneratorNotificationService>();
            var consumer = new CreatePdfsFromHtmlUsingTEBulkConsumer(
                Mock.Of<ILogger<CreatePdfsFromHtmlUsingTEBulkConsumer>>(),
                flow.StorageHelper.Object,
                flow.EngineProvider.Object,
                Mock.Of<IPdfGeneratorRepository>(),
                notifications.Object,
                new TemplateRenderingService(Mock.Of<ILogger<TemplateRenderingService>>()));

            await consumer.Consume(new CreatePdfsFromHtmlUsingTEBulkEvent
            {
                MessageCoRelationId = "corr-bulk",
                ProjectKey = "project-1",
                Engine = 1,
                CreateFromHtmlCommands =
                [
                    new CreateFromHtmlUsingTEForBulkCommand { TemplateFileId = "tpl-1", OutputPdfFileId = "a", OutputPdfFileName = "a.pdf", MetaDataList = [new PdfMetaData { Key = "Name", Value = "First" }] },
                    new CreateFromHtmlUsingTEForBulkCommand { TemplateFileId = "tpl-1", OutputPdfFileId = "b", OutputPdfFileName = "b.pdf", MetaDataList = [new PdfMetaData { Key = "Name", Value = "Second" }] }
                ]
            });

            Assert.Equal(["<p>First</p>", "<p>Second</p>"], flow.ConvertedHtml);
            flow.VerifySaved("a", "a.pdf", "Blocks-PDF-TE-Bulk-Generated-Files");
            flow.VerifySaved("b", "b.pdf", "Blocks-PDF-TE-Bulk-Generated-Files");
            notifications.Verify(x => x.NotifyCreatePdfsFromHtmlUsingTEBulkEvent(true, "corr-bulk", "project-1", 2, 0), Times.Once);
        }

        [Fact]
        public async Task Consume_MissingTemplate_SavesNothingAndReportsFailure()
        {
            var flow = new PdfFlow(templateHtml: null);
            var notifications = new Mock<IPdfGeneratorNotificationService>();
            var consumer = new CreatePdfsFromHtmlUsingTEConsumer(
                Mock.Of<ILogger<CreatePdfsFromHtmlUsingTEConsumer>>(),
                flow.StorageHelper.Object,
                flow.EngineProvider.Object,
                Mock.Of<IPdfGeneratorRepository>(),
                notifications.Object,
                new TemplateRenderingService(Mock.Of<ILogger<TemplateRenderingService>>()));

            await consumer.Consume(new CreatePdfsFromHtmlUsingTEEvent
            {
                MessageCoRelationId = "corr-2",
                ProjectKey = "project-1",
                Engine = 1,
                CreateFromHtmlCommands = [new CreateFromHtmlUsingTECommand { TemplateFileId = "missing", OutputPdfFileId = "out-2" }]
            });

            Assert.Empty(flow.ConvertedHtml);
            flow.StorageHelper.Verify(x => x.SavePdfToStorage(
                It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Never);
            notifications.Verify(x => x.NotifyCreatePdfsFromHtmlUsingTEEvent(false, "corr-2", "project-1"), Times.Once);
        }

        /// <summary>
        /// Storage serves one template (or none), the PDF engine records the HTML it is given,
        /// and saving the PDF is recorded instead of uploaded.
        /// </summary>
        private sealed class PdfFlow
        {
            public Mock<PdfStorageHelper> StorageHelper { get; }
            public Mock<IPdfEngineProvider> EngineProvider { get; } = new();
            public List<string> ConvertedHtml { get; } = [];

            public PdfFlow(string? templateHtml)
            {
                var storage = new Mock<IStorageDriverService>();
                storage
                    .Setup(x => x.GetUrlForDownloadFileAsync(It.IsAny<GetFileRequest>()))
                    .ReturnsAsync((GetFileRequest r) => templateHtml == null || r.FileId != "tpl-1"
                        ? null
                        : new FileResponse { Url = "https://storage.example/tpl-1" });

                var handler = new FakeHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(templateHtml ?? string.Empty)
                });
                var factory = new Mock<IHttpClientFactory>();
                factory.Setup(x => x.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));

                StorageHelper = new Mock<PdfStorageHelper>(
                    Mock.Of<ILogger<PdfStorageHelper>>(), storage.Object, factory.Object, null!)
                { CallBase = true };
                StorageHelper
                    .Setup(x => x.SavePdfToStorage(
                        It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, string>?>(),
                        It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
                    .ReturnsAsync(true);

                var engine = new Mock<IPdfEngine>();
                engine
                    .Setup(x => x.ConvertHtmlToPdfAsync(It.IsAny<string>(), It.IsAny<PdfGenerationOptions>()))
                    .ReturnsAsync((string html, PdfGenerationOptions _) =>
                    {
                        ConvertedHtml.Add(html);
                        return new MemoryStream([0x25, 0x50, 0x44, 0x46]); // "%PDF"
                    });
                EngineProvider.Setup(x => x.GetEngine(It.IsAny<int>())).Returns(engine.Object);
            }

            public void VerifySaved(string fileId, string fileName, string container) =>
                StorageHelper.Verify(x => x.SavePdfToStorage(
                    It.Is<Stream>(s => s.Length > 0), fileId, fileName, It.IsAny<Dictionary<string, string>?>(),
                    container, "project-1", It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()), Times.Once);
        }
    }
}
