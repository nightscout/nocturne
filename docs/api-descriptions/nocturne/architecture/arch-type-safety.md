---
displayName: Type safety pipeline
standalone: true
---
How a type defined once in .NET reaches the web app, so the frontend never declares its own copy of an API model.

<!-- diagram: type-safety-pipeline.mmd -->

## Stages

The pipeline runs as part of the API build, in four stages. The last three each read what NSwag writes, and none reads another's output:

1. **NSwag** reads the controllers and writes an OpenAPI document and a typed TypeScript client.
2. **The Zod generator** reads that OpenAPI document and the enums of the client, and writes a validator for each schema.
3. **The known clients generator** reads the OpenAPI document and writes the list of known OAuth clients.
4. **Remote function codegen** reads the OpenAPI document and the client, and writes a SvelteKit remote function for each controller action marked `[RemoteQuery]`, `[RemoteCommand]` or `[RemoteFormData]`.

The NSwag client, its OpenAPI document, the Zod schemas and the known OAuth clients go to `src/Web/packages/api-client/src/`, the `@nocturne/api-client` package that the app and the bot both import. The remote functions go to `src/Web/packages/app/src/lib/api/generated/`. Neither is committed: the build regenerates them.

## Two OpenAPI documents

The build-time document feeds code generation. It has one tag per controller, so the client has one class per controller.

The documents in this reference are produced at run time by a second pipeline, and are grouped by area for reading. A change to how this reference is grouped does not change the generated client.

## When the client is stale

The whole pipeline runs only when the public surface of the API, the NSwag configuration or `Directory.Packages.props` (which pins the NSwag version) changes, or when a file NSwag wrote is missing. A later stage runs on its own when its generator changes or a file it wrote is missing. To force all of it:

```bash
dotnet build src/API/Nocturne.API/Nocturne.API.csproj -p:GenerateNSwagClient=true
```
