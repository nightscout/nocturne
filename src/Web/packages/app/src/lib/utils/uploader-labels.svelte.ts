import type { UploaderApp } from "@nocturne/api-client";

function uploaderDescriptions(): Record<string, string> {
  return {
    xdrip: "Open-source CGM app for Android",
    xdrip4ios: "Open-source CGM app for iOS",
    zukka: "xDrip4iOS from the App Store",
    spike: "CGM app for iOS",
    juggluco: "Libre CGM app for Android",
    glucotracker: "Glucose tracking app for Android",
    loop: "Automated insulin dosing for iOS",
    aaps: "Automated insulin dosing for Android",
    trio: "Automated insulin dosing for iOS",
    iaps: "Automated insulin dosing for iOS",
    rockit: "Automated insulin dosing",
    "nightscout-uploader": "Android uploader for Nightscout-compatible sites",
    prelude: "CGM follower app for Android",
  };
}

/** Get the description for an uploader app */
export function getUploaderDescription(uploader: UploaderApp): string {
  return uploaderDescriptions()[uploader.id ?? ""] ?? "";
}
