export const byId = id => document.getElementById(id);

export function el(tag, value, className) {
  const node = document.createElement(tag);
  if (value !== undefined) node.textContent = value;
  if (className) node.className = className;
  return node;
}

export function icon(id) {
  const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
  const use = document.createElementNS(svg.namespaceURI, "use");
  use.setAttribute("href", "#" + id);
  svg.setAttribute("aria-hidden", "true");
  svg.append(use);
  return svg;
}

export function action(label, key, fn, className = "") {
  const button = el("button", label, className);
  button.type = "button";
  button.dataset.key = key;
  button.addEventListener("click", fn);
  return button;
}

export function replaceContent(target, content) {
  const focused = target.contains(document.activeElement) && document.activeElement.dataset.key;
  target.replaceChildren(content);
  if (focused) target.querySelector('[data-key="' + CSS.escape(focused) + '"]')?.focus({preventScroll: true});
}

export function tableCell(label, item) {
  const cell = el("td");
  cell.dataset.label = label;
  cell.append(item);
  return cell;
}

export function restoreFocus(target, key) {
  const rows = byId(target);
  const button = rows.querySelector('[data-key="' + CSS.escape(key) + '"]');
  (button ?? rows.closest(".table-wrap")).focus({preventScroll: true});
}
