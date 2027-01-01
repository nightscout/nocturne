/**
 * `plural` (see `./plural.ts`) for a number written in `locale`. For code that cannot load the
 * preference store: bind the result to the name `plural`, which is the one wuchale recognises.
 */
export const pluralFor =
  (locale: string | undefined) =>
  (
    n: number,
    forms: string[],
    rule: (n: number) => number = (count) => (count === 1 ? 0 : 1)
  ): string => {
    const form = forms[rule(n)] ?? forms[forms.length - 1] ?? "";
    return form.replace("#", n.toLocaleString(locale));
  };
