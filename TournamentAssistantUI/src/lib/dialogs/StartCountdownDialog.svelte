<script lang="ts">
  import Dialog, { Header, Title, Content, Actions } from "@smui/dialog";
  import Button, { Label } from "@smui/button";
  import Textfield from "@smui/textfield";

  const MIN_COUNTDOWN_SECONDS = 0.5;
  const DEFAULT_COUNTDOWN_SECONDS = 10;
  const STORAGE_KEY = "startCountdownSeconds";

  export let open = false;
  export let onStartClick = (countdownMs: number) => {};

  const loadSavedSeconds = () => {
    try {
      const saved = Number(window.localStorage.getItem(STORAGE_KEY));
      if (Number.isFinite(saved) && saved >= MIN_COUNTDOWN_SECONDS) {
        return saved;
      }
    } catch {
    }
    return DEFAULT_COUNTDOWN_SECONDS;
  };

  let seconds = loadSavedSeconds();

  $: if (open) seconds = loadSavedSeconds();

  $: canStart = Number.isFinite(seconds) && seconds >= MIN_COUNTDOWN_SECONDS;

  const start = () => {
    try {
      window.localStorage.setItem(STORAGE_KEY, `${seconds}`);
    } catch {
    }

    onStartClick(Math.round(seconds * 1000));
    open = false;
  };
</script>

<Dialog bind:open scrimClickAction="" escapeKeyAction="">
  <Header>
    <Title>Start With Countdown</Title>
  </Header>
  <Content>
    <Textfield
      bind:value={seconds}
      type="number"
      input$min={MIN_COUNTDOWN_SECONDS}
      input$step="0.5"
      label="Countdown (seconds)"
      variant="outlined"
      style="width: 100%;"
    />
    {#if !canStart}
      <div class="hint">The countdown must be at least {MIN_COUNTDOWN_SECONDS} seconds</div>
    {/if}
  </Content>
  <Actions>
    <Button>
      <Label>Cancel</Label>
    </Button>
    <Button on:click={start} disabled={!canStart}>
      <Label>Start</Label>
    </Button>
  </Actions>
</Dialog>

<style lang="scss">
  .hint {
    margin-top: 8px;
    color: var(--mdc-theme-error, #b00020);
    font-size: 0.85rem;
  }
</style>
