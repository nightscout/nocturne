import type { DataCategory, DataCategoryScope } from "./data-categories";

function categoryNames(): Record<DataCategoryScope, string> {
  return {
    "glucose.read": "Blood glucose",
    "treatments.read": "Treatments",
    "devices.read": "Device status",
    "therapy.read": "Therapy settings",
    "alerts.read": "Alerts",
    "heartrate.read": "Heart rate",
    "stepcount.read": "Step count",
    "sleep.read": "Sleep",
    "food.read": "Food & meals",
    "reports.read": "Reports",
  };
}

function categoryDescriptions(): Record<DataCategoryScope, string> {
  return {
    "glucose.read": "CGM readings and current value",
    "treatments.read": "Insulin doses and carb entries",
    "devices.read": "Pump, CGM, and closed-loop status, including IOB and automated insulin",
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
  return categoryNames()[category.scope];
}

export function dataCategoryDescription(category: DataCategory): string {
  return categoryDescriptions()[category.scope];
}
