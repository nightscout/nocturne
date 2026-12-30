import type { ConnectorPerson } from "@nocturne/api-client";

const plain = (value: string) => value.trim().replace(/\s+/g, " ").toLowerCase();

/** Whether two values of a setting that names a person are the same text, as the sync compares them. */
export function isSamePersonSetting(one: string, other: string): boolean {
  return plain(one) === plain(other);
}

/**
 * The people that a setting names. More than one when they share the name; none for a blank
 * setting.
 */
export function peopleNamedBy(people: ConnectorPerson[], setting: string): ConnectorPerson[] {
  if (setting.trim() === "") return [];
  const byId = people.filter((person) => isSamePersonSetting(person.id ?? "", setting));
  if (byId.length > 0) return byId;
  return people.filter((person) =>
    person.otherNames?.some((name) => isSamePersonSetting(name, setting))
  );
}

/** The one person that a setting names, or undefined when it names nobody or several. */
export function onlyPersonNamedBy(
  people: ConnectorPerson[],
  setting: string
): ConnectorPerson | undefined {
  const [person, ...others] = peopleNamedBy(people, setting);
  return others.length === 0 ? person : undefined;
}
