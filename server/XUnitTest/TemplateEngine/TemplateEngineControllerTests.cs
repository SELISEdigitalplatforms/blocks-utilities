using Api.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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

        // GenerateRenderedFile, GenerateRenderedFileBulk and the three filtered-query actions are
        // turned off: they always answer 403 and never call the template engine service.
        [Fact]
        public void GenerateRenderedFile_ReturnsForbidden() => AssertForbidden(_controller.GenerateRenderedFile());

        [Fact]
        public void GenerateRenderedFileBulk_ReturnsForbidden() => AssertForbidden(_controller.GenerateRenderedFileBulk());

        [Fact]
        public void CreateFileWithFilteredMongoQuery_ReturnsForbidden() => AssertForbidden(_controller.CreateFileWithFilteredMongoQuery());

        [Fact]
        public void CreateFileWithFilteredMongoQueryBulk_ReturnsForbidden() => AssertForbidden(_controller.CreateFileWithFilteredMongoQueryBulk());

        [Fact]
        public void CreateMultipleFileWithFilteredMongoQuery_ReturnsForbidden() => AssertForbidden(_controller.CreateMultipleFileWithFilteredMongoQuery());

        private void AssertForbidden(IActionResult result)
        {
            var status = Assert.IsType<StatusCodeResult>(result);
            Assert.Equal(StatusCodes.Status403Forbidden, status.StatusCode);
            _templateEngineService.VerifyNoOtherCalls();
        }
    }
}
