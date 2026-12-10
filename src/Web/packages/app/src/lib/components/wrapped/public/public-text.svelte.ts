// The words of a public year-in-review page that are not a slide's own.
import type { CardFigure, CardText } from "../share/card-text.svelte.js";

/** The small top label a viewer sees: the year in review is someone else's. */
export function viewerLabel(): string {
  return "A shared year in review";
}

/** The page title and the link preview's title. */
export function publicTitle(year: number): string {
  return `A year in review: ${year}`;
}

/** The link preview's description for a whole story. */
export function storyDescription(): string {
  return "See a year of glucose data as a short story.";
}

function figureText(figure: CardFigure): string {
  const value = figure.unit ? `${figure.value} ${figure.unit}` : figure.value;
  return [figure.over, value, figure.label].filter(Boolean).join(" ");
}

const sentence = (part: string) => (/[.!?]$/.test(part) ? part : `${part}.`);

/** A card's words as one passage, in the order the card sets them: its alternative text. */
export function cardPassage(text: CardText | null): string {
  if (!text) return "A card from a year in review.";
  const figures = text.figures.map(figureText);
  const parts = text.figureFirst ? [...figures, text.lead] : [text.lead, ...figures];
  return parts.filter(Boolean).map(sentence).join(" ");
}
