export const resolve = (path: string, params: Record<string, string> = {}) =>
  path.replace(/\[(?:\.\.\.)?(\w+)\]/g, (_, name) => params[name]);
export const asset = (path: string) => path;
