<script lang="ts">
  import StepSidebar from "./StepSidebar.svelte";

  let { currentStep }: { currentStep: number } = $props();

  const STEPS = [
    { id: "who", label: "Who it is for" },
    { id: "path", label: "Choose your path" },
    { id: "units", label: "Units and timezone" },
    { id: "connect", label: "Connect a data source" },
  ];
</script>

<!-- Wide enough for the wizard's container query to show the step list. -->
<div class="@container/wizard w-[64rem]">
  <div class="w-80">
    <StepSidebar
      path="fresh"
      {currentStep}
      steps={STEPS}
      voice={{ kind: "named", name: "Anna" }}
      onJumpToStep={() => {}}
    />
  </div>
</div>
