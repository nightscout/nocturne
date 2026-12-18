// Keys are the nutrient ids lowercased with underscores removed, so no key reads as a message to Wuchale.
function nutrientLabels(): Record<string, string> {
  return {
    biotin: "Biotin",
    caffeine: "Caffeine",
    calcium: "Calcium",
    chloride: "Chloride",
    carbohydrates: "Carbs",
    cholesterol: "Cholesterol",
    chromium: "Chromium",
    copper: "Copper",
    dietaryfiber: "Fiber",
    folicacid: "Folic acid",
    iodine: "Iodine",
    iron: "Iron",
    magnesium: "Magnesium",
    manganese: "Manganese",
    molybdenum: "Molybdenum",
    monounsaturatedfat: "Monounsaturated fat",
    niacin: "Niacin",
    pantothenicacid: "Pantothenic acid",
    phosphorus: "Phosphorus",
    polyunsaturatedfat: "Polyunsaturated fat",
    potassium: "Potassium",
    protein: "Protein",
    riboflavin: "Riboflavin",
    saturatedfat: "Saturated fat",
    selenium: "Selenium",
    sodium: "Sodium",
    sugar: "Sugar",
    thiamin: "Thiamin",
    transfat: "Trans fat",
    unsaturatedfat: "Unsaturated fat",
    vitamina: "Vitamin A",
    vitaminb12: "Vitamin B12",
    vitaminb6: "Vitamin B6",
    vitaminc: "Vitamin C",
    vitamind: "Vitamin D",
    vitamine: "Vitamin E",
    vitamink: "Vitamin K",
    zinc: "Zinc",
    folate: "Folate",
    energyfromfat: "Energy from fat",
  };
}

/** The name of a nutrient a connector sent, or its id when the app has no name for it. */
export function nutrientLabel(nutrient: string | undefined): string {
  const id = nutrient ?? "";
  return nutrientLabels()[id.toLowerCase().replaceAll("_", "")] ?? id;
}
