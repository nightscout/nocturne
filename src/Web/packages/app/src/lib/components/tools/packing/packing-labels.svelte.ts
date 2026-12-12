import type { SupplyCategoryId, SupplyItemId } from "./packing-config";

function categoryLabels(): Record<SupplyCategoryId, string> {
  return {
    insulin: "Insulin",
    // @wc-include
    cgm: "CGM",
    pump: "Pump",
    testing: "Testing",
    emergency: "Emergency",
  };
}

function itemLabels(): Record<SupplyItemId, string> {
  return {
    "rapid-pens": "Rapid-acting pens/vials",
    "long-pens": "Long-acting pens/vials",
    "pump-reservoirs": "Pump cartridges/reservoirs",
    sensors: "Sensors",
    transmitters: "Transmitters",
    "infusion-sets": "Infusion sets",
    cannulas: "Cannulas",
    "pump-batteries": "Batteries",
    "test-strips": "Test strips",
    lancets: "Lancets",
    "alcohol-swabs": "Alcohol swabs",
    "control-solution": "Control solution",
    glucagon: "Glucagon",
    "glucose-tabs": "Glucose tabs / juice",
    "ketone-strips": "Ketone strips",
  };
}

/** The name of a supply category, by its id. */
export function supplyCategoryLabel(id: SupplyCategoryId): string {
  return categoryLabels()[id];
}

/** The name of a supply item, by its id. */
export function supplyItemLabel(id: SupplyItemId): string {
  return itemLabels()[id];
}
