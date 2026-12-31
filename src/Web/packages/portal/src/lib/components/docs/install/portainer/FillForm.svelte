<script lang="ts">
  import KeyFields from "../KeyFields.svelte";

  // The labels of the template's form, as Portainer shows them.
  const TEMPLATE_FIELDS = [
    { label: "Base domain", name: "BASE_DOMAIN" },
    { label: "Instance key", name: "INSTANCE_KEY" },
    { label: "Data protection key", name: "DATA_PROTECTION_KEY" },
    { label: "PostgreSQL bootstrap password", name: "POSTGRES_PASSWORD" },
    { label: "Migrator role password", name: "POSTGRES_MIGRATOR_PASSWORD" },
    { label: "App role password", name: "POSTGRES_APP_PASSWORD" },
    { label: "Web role password", name: "POSTGRES_WEB_PASSWORD" },
  ];
</script>

<ol class="list-decimal list-inside space-y-3 text-muted-foreground mb-8">
  <li>Navigate to <strong class="text-foreground">App Templates</strong> in the sidebar.</li>
  <li>Find <strong class="text-foreground">Nocturne</strong> in the list and select it.</li>
  <li>
    Fill in the configuration form. Copy each value below into the field with the same name.
    <KeyFields fields={TEMPLATE_FIELDS} keysStep="keys" />
  </li>
  <li>
    Leave the other fields as they are. The form has no fields for Discord, Telegram, Slack or
    WhatsApp. You can configure them later.
  </li>
  <li>Select <strong class="text-foreground">Deploy the stack</strong>.</li>
</ol>
