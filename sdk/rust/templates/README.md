# Rust SDK template overrides

`reqwest/api.mustache` is the stock template from openapi-generator **v7.21.0**
(`modules/openapi-generator/src/main/resources/rust/reqwest/api.mustache`) with
two changes, both for a form field whose schema is a `$ref` (today only
`slideKind` of `POST /api/v4/wrapped/links/card`). Upstream tracks the first as
item 3 of OpenAPITools/openapi-generator#25020; v7.28.0 still has both.

1. **Parameter type.** The template writes `models::` before the type of every
   parameter that is not a primitive, a string or a container. A form field's
   type comes from `AbstractRustCodegen.getTypeDeclaration`, which already
   qualifies a model as `models::<Name>`, so the stock template declares
   `models::models::WrappedSlideKind` and the crate does not compile (E0433).
   The prefix is now skipped for form parameters (`{{^isFormParam}}`), in both
   the function signature and the grouped-parameters struct.
2. **Enum value in a multipart form.** An optional, non-primitive multipart
   field is written with `serde_json::to_string`, which sends an enum as the
   JSON string `"cover"`, quotes included, and the API rejects it. An enum
   (`{{#isEnumRef}}`) is now written with its `Display`, the bare value
   `cover`, as the query parameters already are. A model-typed field still goes
   as JSON.

The `sdk-rust` job in `.github/workflows/tests.yml` generates and type-checks the
crate on every pull request that changes .NET code or `sdk/**`, so a generator
bump that breaks this override, or a new endpoint the stock template cannot
build, fails there rather than in the release run. A generator bump has to
refresh this file from the new version's template and reapply both changes.
