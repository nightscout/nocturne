import { readScopeName } from "#lib/constants/scope-labels.svelte.js";
import type { DataCategory, DataCategoryScope } from "./data-categories";

function categoryDescriptions(): Record<DataCategoryScope, string> {
  return {
    "glucose.read": "CGM readings and current value",
    "treatments.read": "Insulin doses and carb entries",
    "devices.read":
      "Pump, CGM, and closed-loop status, including IOB, automated insulin, the device name, and the text messages of the loop",
    "therapy.read": "Basal rates, carb ratios, sensitivity and targets",
    "alerts.read": "Alarms that are firing now",
    "heartrate.read": "Data from wearables",
    "stepcount.read": "Daily activity totals",
    "sleep.read": "Sleep sessions and stages",
    "food.read": "Meals and nutrition log",
    "reports.read": "Shareable reports",
  };
}

export function dataCategoryName(category: DataCategory): string {
  return readScopeName(category.scope);
}

export function dataCategoryDescription(category: DataCategory): string {
  return categoryDescriptions()[category.scope];
}
