using Microsoft.Extensions.Logging;
using Moq;
using Utility.DomainService.TemplateEngine.service;

namespace XUnitTest.TemplateEngine
{
    public class TemplateRenderingServiceTests
    {
        private readonly TemplateRenderingService _service;

        public TemplateRenderingServiceTests()
        {
            var loggerMock = new Mock<ILogger<TemplateRenderingService>>();
            _service = new TemplateRenderingService(loggerMock.Object);
        }

        [Fact]
        public void RenderTemplateWithJson_RendersSimpleTemplate()
        {
            var template = "Hello {{ name }}!";
            var json = "{ \"name\": \"Mahmud\" }";

            var result = _service.RenderTemplateWithJson(template, json);

            Assert.Equal("Hello Mahmud!", result.Trim());
        }

        [Fact]
        public void RenderTemplateWithJson_AddsSecurityToken()
        {
            var template = "{{ securityToken }}";
            var json = "{}";

            var result = _service.RenderTemplateWithJson(template, json);

            Assert.Equal("", result); // securityToken defaults to empty string
        }

        [Fact]
        public void RenderTemplateWithJson_HandlesEmptyJson()
        {
            var template = "Test";
            var json = "{}";

            var result = _service.RenderTemplateWithJson(template, json);

            Assert.Equal("Test", result);
        }

        [Fact]
        public void RenderTemplateWithJson_IteratesNestedObjectList()
        {
            var template = "{% for s in Signatures %}[{{ s.DisplayName }}]{% endfor %}";
            var json = "{ \"Signatures\": [ { \"DisplayName\": \"Ada\" }, { \"DisplayName\": \"Bob\" } ] }";

            var result = _service.RenderTemplateWithJson(template, json);

            Assert.Equal("[Ada][Bob]", result);
        }

        [Fact]
        public void RenderTemplateWithJson_ResolvesNestedObjectProperty()
        {
            var template = "{{ Owner.Name }} / {{ Owner.Address.City }}";
            var json = "{ \"Owner\": { \"Name\": \"Ada\", \"Address\": { \"City\": \"Zurich\" } } }";

            var result = _service.RenderTemplateWithJson(template, json);

            Assert.Equal("Ada / Zurich", result);
        }

        [Fact]
        public void RenderTemplateWithJson_IteratesScalarList()
        {
            var template = "{% for t in Tags %}{{ t }},{% endfor %}";
            var json = "{ \"Tags\": [ \"a\", 2, true ] }";

            var result = _service.RenderTemplateWithJson(template, json);

            Assert.Equal("a,2,true,", result);
        }

        [Fact]
        public void RenderTemplateWithJson_KeepsTopLevelScalarTypes()
        {
            // CSharpNamingConvention => PascalCase filter names
            var template = "{{ Count | Plus: 1 }}|{% if Active %}yes{% endif %}|{{ Missing }}|{{ Created | Date: 'yyyy-MM-dd' }}";
            var json = "{ \"Count\": 41, \"Active\": true, \"Missing\": null, \"Created\": \"2026-01-15T10:00:00Z\" }";

            var result = _service.RenderTemplateWithJson(template, json);

            Assert.Equal("42|yes||2026-01-15", result);
        }

        [Theory]
        [InlineData("")]
        [InlineData("[1, 2]")]
        public void RenderTemplateWithJson_NonObjectJson_RendersWithEmptyData(string json)
        {
            var result = _service.RenderTemplateWithJson("Test{{ x }}", json);

            Assert.Equal("Test", result);
        }

        [Fact]
        public void RenderHtmlTemplateWithJson_ShowsMarkupInValuesAsText()
        {
            var template = "<p>{{ Name }}</p>{% for s in Signers %}<i>{{ s.Name }}</i>{% endfor %}<b>{{ Count }}</b>";
            var json = "{ \"Name\": \"<script>fetch('https://x.test')</script>\", \"Signers\": [ { \"Name\": \"<img src=x onerror=alert(1)>\" } ], \"Count\": 3 }";

            var result = _service.RenderHtmlTemplateWithJson(template, json);

            Assert.Equal(
                "<p>&lt;script&gt;fetch(&#39;https://x.test&#39;)&lt;/script&gt;</p><i>&lt;img src=x onerror=alert(1)&gt;</i><b>3</b>",
                result);
        }

        [Fact]
        public void RenderTemplateWithJson_KeepsValuesUnencoded_ForNonHtmlFiles()
        {
            // The same renderer writes CSV and text files; encoding there would corrupt the values.
            var result = _service.RenderTemplateWithJson("{{ Name }}", "{ \"Name\": \"a<b & c\" }");

            Assert.Equal("a<b & c", result);
        }

    }

}
