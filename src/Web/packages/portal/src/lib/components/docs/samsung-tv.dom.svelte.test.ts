import { flushSync, mount, tick, unmount } from "svelte";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { Computer } from "./computer/computer-of.js";
import { computer } from "./computer/computer.svelte.js";
import Page from "../../../content/docs/samsung-tv.svx";

const KEY = "nocturne-docs:computer";

const POSIX = [
  "cd ~/nocturne/nocturne-main",
  `cert="$HOME/SamsungCertificate/nocturne-tv"\nprintf 'Certificate password: '; read -rs password; echo`,
  'dotnet build src/Tv/Nocturne.Tv -c Release "-p:AuthorPath=$cert/author.p12" "-p:AuthorPass=$password" "-p:DistributorPath=$cert/distributor.p12" "-p:DistributorPass=$password"',
  'sdb="$HOME/.tizen-extension-platform/server/sdktools/data/tools/sdb"\n"$sdb" connect 192.168.1.50\n"$sdb" install src/Tv/Nocturne.Tv/bin/Release/tizen90/*.tpk',
  '"$sdb" shell 0 was_execute NocturneTv.app',
];
const COMMANDS: Record<Computer, string[]> = {
  windows: [
    "cd C:\\nocturne\\nocturne-main",
    '$cert = "$HOME\\SamsungCertificate\\nocturne-tv"\n$secret = Read-Host "Certificate password" -AsSecureString',
    '$password = [Net.NetworkCredential]::new("", $secret).Password\ndotnet build src\\Tv\\Nocturne.Tv -c Release "-p:AuthorPath=$cert\\author.p12" "-p:AuthorPass=$password" "-p:DistributorPath=$cert\\distributor.p12" "-p:DistributorPass=$password"',
    '$sdb = "$HOME\\.tizen-extension-platform\\server\\sdktools\\data\\tools\\sdb.exe"\n& $sdb connect 192.168.1.50\n& $sdb install (Get-Item src\\Tv\\Nocturne.Tv\\bin\\Release\\tizen90\\*.tpk).FullName',
    "& $sdb shell 0 was_execute NocturneTv.app",
  ],
  macos: POSIX,
  linux: POSIX,
};

/** Words that the page has for this system, and for no other one. */
const OWN_WORDS: Record<Computer, string[]> = {
  windows: [
    "Windows 11 (64-bit). On Windows 10 Home or Pro the tools may not work, because Microsoft does not support the .NET 11 SDK there.",
    "Network & internet",
    "type PowerShell",
    "cannot find sdb.exe",
    "such as C:\\nocturne.",
    "folder SamsungCertificate\\nocturne-tv in",
    "starts with $cert,",
  ],
  macos: ["macOS 15 or later.", "System Preferences", "Cmd + Shift + P", "Press Cmd + Space"],
  linux: ["Ubuntu 22.04 or later, 64-bit.", "the gear beside", "Open the list of apps"],
};
const SYSTEMS = Object.keys(OWN_WORDS) as Computer[];

let shown: ReturnType<typeof mount> | undefined;
const writeText = vi.fn(async (_text: string) => {});

function show() {
  shown = mount(Page, { target: document.body });
  flushSync();
}

const all = (selector: string) => [...document.querySelectorAll<HTMLElement>(selector)];
const code = () => all("pre code").map((el) => el.textContent);
const text = () => document.body.textContent!.replace(/\s+/g, " ");

beforeEach(() => {
  window.plausible = () => {};
  Object.defineProperty(navigator, "clipboard", { configurable: true, value: { writeText } });
  computer.started = false;
  computer.current = null;
  vi.spyOn(navigator, "userAgent", "get").mockReturnValue("a phone");
});

afterEach(() => {
  if (shown) void unmount(shown);
  shown = undefined;
  document.body.innerHTML = "";
  localStorage.clear();
  writeText.mockClear();
  vi.restoreAllMocks();
});

describe("the Samsung TV page", () => {
  it.each(SYSTEMS)("has the commands and the words of %s alone", (system) => {
    localStorage.setItem(KEY, system);
    show();
    expect(code()).toEqual(COMMANDS[system]);
    for (const words of OWN_WORDS[system]) expect(text()).toContain(words);
    expect(text()).toContain(
      "This folder contains the file global.json. If you extracted the source code into another folder, change the command."
    );
    for (const other of SYSTEMS.filter((name) => name !== system)) {
      for (const words of OWN_WORDS[other]) expect(text()).not.toContain(words);
    }
    // A component at the start of a line of markdown would cut its sentence in two paragraphs.
    const titles = all("[role=note] > p");
    for (const paragraph of all("p").filter((el) => !titles.includes(el))) {
      expect(paragraph.textContent!.trim()).toMatch(/[.:?]$/);
    }
    if (system !== "windows") {
      expect(text()).not.toMatch(/PowerShell|sdb\.exe|\\/);
      expect(text()).toContain("a new folder with the name nocturne in your user folder");
    }
    if (system !== "macos") expect(text()).toContain("Ctrl + Shift + P");
    else expect(text()).not.toContain("Ctrl +");
  });

  it("has all of them, each with its name, until there is a choice", () => {
    show();
    expect(computer.current).toBeNull();
    expect(new Set(code())).toEqual(new Set([...COMMANDS.windows, ...POSIX]));
    for (const words of Object.values(OWN_WORDS).flat()) {
      // In the sentences, the name of the system comes between the words.
      if (!/^(such|folder|starts)/.test(words)) expect(text()).toContain(words);
    }
    expect(text()).toContain("press Ctrl + Shift + P (Windows and Linux) or Cmd + Shift + P (Mac)");
    const labels = all("p").map((el) => el.textContent);
    for (const label of ["Windows", "Mac", "Linux", "Mac and Linux"]) {
      expect(labels).toContain(label);
    }
  });

  it("starts on the system of the computer, and does not keep it", () => {
    vi.spyOn(navigator, "userAgent", "get").mockReturnValue("Mozilla/5.0 (Windows NT 10.0)");
    show();
    expect(code()).toEqual(COMMANDS.windows);
    expect(localStorage.getItem(KEY)).toBeNull();
  });

  it("offers the three systems in a named group, and keeps the answer", async () => {
    show();
    const group = all("[role=radiogroup]")[0];
    const name = document.getElementById(group.getAttribute("aria-labelledby")!);
    expect(name!.textContent).toBe("Which computer do you use to install the app?");
    const radios = all("[role=radio]");
    expect(radios.map((el) => el.textContent!.trim())).toEqual(["Windows", "Mac", "Linux"]);
    radios[1].click();
    flushSync();
    await tick();
    expect(radios.map((el) => el.getAttribute("aria-checked"))).toEqual(["false", "true", "false"]);
    expect(code()).toEqual(COMMANDS.macos);
    expect(localStorage.getItem(KEY)).toBe("macos");
  });

  it.each(SYSTEMS)("copies each command of %s as it shows it", async (system) => {
    localStorage.setItem(KEY, system);
    show();
    for (const copy of all('button[aria-label="Copy to clipboard"]')) {
      copy.click();
      await tick();
    }
    expect(writeText.mock.calls.map(([copied]) => copied)).toEqual(COMMANDS[system]);
  });

  it("lets a person start the question before they type the password", () => {
    show();
    const order =
      "Paste these commands, and press Enter. Wait until the window says Certificate password. " +
      "Then type the password, and press Enter. The window does not show the password.";
    const line = all("p").find((el) => el.textContent!.replace(/\s+/g, " ").trim() === order)!;
    const secrets = all("pre").filter((el) => /Read-Host|read -rs/.test(el.textContent!));
    expect(secrets).toHaveLength(2);
    for (const block of secrets) {
      expect(block.textContent).toContain("Certificate password");
      // Nothing comes after the question in its block: a terminal could take it as the password.
      expect(block.textContent!.trim().split("\n").at(-1)).toMatch(/Read-Host|read -rs/);
      expect(line.compareDocumentPosition(block) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
    }
  });

  it("sends a person to the test that reaches the TV, and says which rules can do it", () => {
    show();
    const links = all("a").filter((el) => /^send a test alert$/i.test(el.textContent!));
    expect(links.map((el) => el.getAttribute("href"))).toEqual([
      "/docs/alerts/building-rules#testing-a-rule",
      "/docs/alerts/building-rules#testing-a-rule",
    ]);
    expect(text()).toContain(
      "The TV shows a test alert only if the rule has the channel Device with TV selected"
    );
  });

  it("keeps its warnings, and says what to do", () => {
    show();
    for (const words of [
      "Do not use the TV as your only alarm",
      "A TV without a connection shows no alerts",
      "Nocturne never counts an alert on a TV as an alert that reached a person",
      "It may not work on every model.",
      "Before you use the TV as one of your alarms, test it: with HDMI, for a whole night, after a power cut, and with Voice Guide if you use it.",
      "Alerts may not come up on your TV in the situations below.",
      "The voice belongs to the TV, and it can fail, stop or stay silent without telling you.",
      "The app may stop when the certificate expires. Write down the date, and renew it in time. Do not depend on the TV.",
      "After a power cut, open Nocturne once and make sure that it shows the glucose.",
    ]) {
      expect(text()).toContain(words);
    }
  });
});
