<script lang="ts">
  import StepSidebar from "./StepSidebar.svelte";

  let {
    currentStep,
    furthestStep = currentStep,
    onJumpToStep = () => {},
  }: {
    currentStep: number;
    furthestStep?: number;
    onJumpToStep?: (index: number) => void;
  } = $props();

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
      {furthestStep}
      steps={STEPS}
      voice={{ kind: "named", name: "Anna" }}
      {onJumpToStep}
    />
  </div>
</div>
