import type { ProfileIconId } from "./profile-icons";

function iconNames(): Record<ProfileIconId, string> {
  return {
    user: "User",
    "user-circle": "User circle",
    heart: "Heart",
    "heart-pulse": "Heart pulse",
    activity: "Activity",
    syringe: "Syringe",
    pill: "Pill",
    droplet: "Droplet",
    target: "Target",
    sun: "Sun",
    moon: "Moon",
    sunrise: "Sunrise",
    sunset: "Sunset",
    dumbbell: "Dumbbell",
    bike: "Bike",
    footprints: "Footprints",
    utensils: "Utensils",
    coffee: "Coffee",
    cake: "Cake",
    baby: "Baby",
    briefcase: "Briefcase",
    home: "Home",
    plane: "Plane",
    zap: "Zap",
    shield: "Shield",
    star: "Star",
    sparkles: "Sparkles",
    clock: "Clock",
    calendar: "Calendar",
    "trending-up": "Trending up",
  };
}

export function profileIconName(id: ProfileIconId): string {
  return iconNames()[id];
}
