using Api.Controllers;
using Moq;
using Utility.DomainService.TemplateEngine;
using Utility.DomainService.TemplateEngine.service;

namespace XUnitTest.TemplateEngine
{
    public class TemplateEngineControllerTests
    {
        private readonly Mock<ITemplateEngineService> _templateEngineService = new();
        private readonly TemplateEngineController _controller;

        public TemplateEngineControllerTests()
        {
            _controller = new TemplateEngineController(
                _templateEngineService.Object);
        }

        [Fact]
        public async Task RenderWithJSON_Returns_Service_Response()
        {
            var request = new RenderWithJsonRequest();
            var response = new RenderWithJsonResponse();
            _templateEngineService.Setup(s => s.RenderWithJsonAsync(request)).ReturnsAsync(response);

            var result = await _controller.RenderWithJSON(request);

            Assert.Same(response, result);
        }

        [Fact]
        public async Task RenderWithJSONBulk_Returns_Service_Response()
        {
            var request = new RenderWithJsonBulkRequest();
            var response = new RenderWithJsonBulkResponse();
            _templateEngineService.Setup(s => s.RenderWithJsonBulkAsync(request)).ReturnsAsync(response);

            var result = await _controller.RenderWithJSONBulk(request);

            Assert.Same(response, result);
        }

        // The actions that read a collection named in the request (GenerateRenderedFile*,
        // CreateFileWithFilteredMongoQuery*, CreateMultipleFileWithFilteredMongoQuery) were removed.
        // Only the render actions, whose data comes from the caller, may exist.
        [Fact]
        public void Controller_ExposesOnlyTheRenderActions()
        {
            var actions = typeof(TemplateEngineController)
                .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)
                .Select(m => m.Name)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(new[] { "RenderWithJSON", "RenderWithJSONBulk" }, actions);
        }
    }
}
