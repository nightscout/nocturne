<script lang="ts">
  import type {
    ConnectorPeopleResult,
    ConnectorPerson,
    VerifyConnectorCredentialsRequest,
  } from "@nocturne/api-client";
  import { Button } from "#lib/components/ui/button/index.js";
  import { Label } from "#lib/components/ui/label/index.js";
  import * as RadioGroup from "#lib/components/ui/radio-group/index.js";
  import { peopleListFailure } from "#lib/connectors/people-list-failure.svelte.js";
  import { describeSubmitError } from "#lib/forms/submit-error.js";
  import Loader2 from "@lucide/svelte/icons/loader-circle";
  import Users from "@lucide/svelte/icons/users";

  interface Props {
    /** The id in the form's field, typed or chosen. */
    value: string;
    /** What the form signs in with now. The list belongs to it, and is hidden when it changes. */
    signIn: VerifyConnectorCredentialsRequest;
    onList: (signIn: VerifyConnectorCredentialsRequest) => Promise<ConnectorPeopleResult>;
    onChoose: (id: string) => void;
  }

  const { value, signIn, onList, onChoose }: Props = $props();

  const uid = $props.id();

  let loading = $state(false);
  let answer = $state.raw<{
    signIn: string;
    people: ConnectorPerson[];
    failure: string | null;
  } | null>(null);

  const signInKey = $derived(JSON.stringify(signIn));
  const shown = $derived(answer?.signIn === signInKey ? answer : null);

  const sameId = (one: string, other: string) =>
    one.trim().toLowerCase() === other.trim().toLowerCase();
  const chosen = $derived(shown?.people.find((person) => sameId(person.id ?? "", value))?.id ?? "");

  async function showPeople() {
    const asked = signInKey;
    loading = true;
    answer = null;
    try {
      const result = await onList(signIn);
      answer = { signIn: asked, people: result.people ?? [], failure: peopleListFailure(result) };
    } catch (e) {
      answer = {
        signIn: asked,
        people: [],
        failure: describeSubmitError(e, "Nocturne could not get the list of people."),
      };
    } finally {
      loading = false;
    }
  }
</script>

<div class="space-y-3">
  <Button variant="outline" size="sm" onclick={showPeople} disabled={loading}>
    {#if loading}
      <Loader2 class="animate-spin" />
    {:else}
      <Users />
    {/if}
    Show people
  </Button>
  <p class="text-sm text-muted-foreground">
    Nocturne signs in to the account and shows the people that it follows. Nocturne does not store
    the names.
  </p>

  <div aria-live="polite">
    {#if answer && !shown}
      <p class="text-sm" data-testid="people-hidden">
        To see the list for these sign-in details, select Show people again.
      </p>
    {:else if shown?.failure}
      <p class="text-sm text-destructive" data-testid="people-failure">{shown.failure}</p>
    {:else if shown && shown.people.length === 0}
      <p class="text-sm" data-testid="people-none">This account does not follow anyone.</p>
    {:else if shown}
      <RadioGroup.Root
        value={chosen}
        onValueChange={onChoose}
        aria-label="People that this account follows"
      >
        {#each shown.people as person, i (person.id)}
          <div class="flex items-start gap-2">
            <RadioGroup.Item value={person.id ?? ""} id="{uid}-{i}" />
            <Label for="{uid}-{i}" variant="option" class="min-w-0">
              <span class="min-w-0">
                {#if person.name}
                  <span class="block">{person.name}</span>
                {/if}
                <span class={["block break-all", person.name && "text-muted-foreground"]}>
                  {person.id}
                </span>
              </span>
            </Label>
          </div>
        {/each}
      </RadioGroup.Root>
      {#if value.trim() !== "" && chosen === ""}
        <p class="mt-2 text-sm text-warning" data-testid="people-not-followed">
          This account does not follow the person in the field above.
        </p>
      {/if}
    {/if}
  </div>
</div>
