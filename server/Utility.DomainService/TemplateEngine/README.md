# Template Engine

Renders [DotLiquid](https://github.com/dotliquid/dotliquid) templates stored in the project's storage with data that the **caller sends**. The template engine never reads the project's database.

## What was removed and why

Five actions took a collection name (`EntityName`) in the request and read that collection from the caller's tenant database:
- `GenerateRenderedFile` and `GenerateRenderedFileBulk` read one document by id.
- `CreateFileWithFilteredMongoQuery`, `CreateFileWithFilteredMongoQueryBulk` and `CreateMultipleFileWithFilteredMongoQuery` ran a caller-written Mongo filter.

The output file returned whole documents. A blocklist of platform collections stopped some of them, but not all of the sensitive ones in the same database (for example `IdpRefreshTokens`, `IdpSessions`, `TenantCertificates`, `SocialLoginCredentials`). A console user is a root-tenant user, so on the root tenant these actions could read platform data. See ARTEX findings #211, #3011 and #2923.

These actions, their worker consumers, events and queues (`blocks_template_generate_file_listener`, `blocks_template_filtered_query_listener`), `MongoQueryHelper` and `TemplateEngineRepository` have all been deleted. Their routes now answer 404. To put data from the database into a document, read it with an API that applies the project's access rules (for example the data gateway), then pass it to `RenderWithJSON` or to the template PDF endpoints.

## Endpoints

Both are `POST`, need `[Authorize]`, and are queued to the Worker. `ProjectKey` must be empty or equal to the caller's tenant (`CallerTenant`).

### `/TemplateEngine/RenderWithJSON`
Renders one template with a JSON object and saves the result as a file.

```json
{
  "projectKey": "my-project",
  "templateFileId": "template-file-id",
  "renderedFileId": "output-file-id",
  "jsonString": "{\"customer\": {\"name\": \"Ada\"}, \"total\": 120}",
  "fileNameExtension": ".html",
  "subscriptionFilterId": "notification-id",
  "notifyOnProcessEnding": true,
  "raiseEventOnProcessEnding": false
}
```

`jsonString` must be a JSON object or array. Any other value is refused before anything is queued.

### `/TemplateEngine/RenderWithJSONBulk`
Same as above for several payloads (`payloads[]`, each with its own `templateFileId`, `renderedFileId`, `jsonString` and `fileNameExtension`), with one `referenceId` for the batch.

## PDFs from a template

PDF generation uses the same renderer through the PdfGenerator module, not through these endpoints:
- `POST /PdfGenerator/CreatePdfsFromHtmlUsingTemplateEngine`
- `POST /PdfGenerator/CreatePdfsFromHtmlUsingTemplateEngineBulk`

Each command names a `templateFileId` and gives the data as `metaDataList` (`key` and `value`). A value may be text, a number, an object or a list. The Worker fetches the template, renders it in-process with `TemplateRenderingService.RenderHtmlTemplateWithJson`, converts the HTML to PDF and saves it. In HTML templates every text value is HTML-encoded, so markup in data shows as text.

```json
{
  "templateFileId": "invoice-template-id",
  "outputPdfFileId": "output-pdf-id",
  "outputPdfFileName": "invoice.pdf",
  "metaDataList": [
    { "key": "Number", "value": "INV-7" },
    { "key": "Customer", "value": { "Name": "Ada" } },
    { "key": "Lines", "value": [ { "Item": "Plan", "Amount": 100 } ] }
  ]
}
```

```liquid
<h1>Invoice {{ Number }}</h1>
<p>{{ Customer.Name }}</p>
{% for line in Lines %}<p>{{ line.Item }}: {{ line.Amount }}</p>{% endfor %}
```

## Components

| Part | What it does |
|---|---|
| `Api/Controllers/TemplateEngineController.cs` | The two render actions |
| `service/TemplateEngineService.cs` | Checks the tenant and the JSON, queues the job |
| `Worker/Consumers/RenderWithJsonConsumer.cs`, `RenderWithJsonBulkConsumer.cs` | Fetch the template, render, save, notify |
| `service/TemplateRenderingService.cs` | DotLiquid rendering (`RenderTemplateWithJson`, `RenderHtmlTemplateWithJson`) |
| `service/StorageHelper.cs` | Reads templates from and writes output to storage |
| `service/TemplateEngineNotificationService.cs` | Sends the completion notification |
| `Utilities/TemplateEngineConstants.cs` | Queues: `blocks_template_render_with_json_listener`, `blocks_template_bulk_operations_listener` |

## Tests

```bash
cd server/XUnitTest
dotnet test --filter "FullyQualifiedName~TemplateEngine|FullyQualifiedName~CreatePdfsFromHtmlUsingTEConsumerTests"
```

`TemplateEngineControllerTests.Controller_ExposesOnlyTheRenderActions` fails if an action is added to the controller, so that a new data-reading action gets a deliberate review.
