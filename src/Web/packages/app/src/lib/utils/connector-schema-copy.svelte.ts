/** What a connector with no runtime settings says in place of its settings. */
export function notConfigurableDescription(): string {
  return "This connector does not support runtime configuration. Configure via environment variables.";
}
