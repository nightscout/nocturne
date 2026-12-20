/** Whether this document is shown inside another one, such as the clock face in an iframe. */
export function isFramedDocument(): boolean {
  return window.self !== window.top;
}
