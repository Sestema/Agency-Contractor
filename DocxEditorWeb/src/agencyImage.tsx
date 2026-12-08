import { DocxEditor } from '@docx-editor.dev/react';
import type { Editor } from '@docx-editor.dev/core';
import { isHosted, postToHost, type AgencyImageKind, type InsertAgencyImageMessage } from './bridge';

const labels: Record<string, string> = {
  uk: 'Печатка агенції',
  cs: 'Razítko agentury',
  ru: 'Печать агентства',
  en: 'Agency stamp',
};

const nextFrame = () => new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));

const drawingIds = () =>
  new Set([...document.querySelectorAll('[data-drawing-node-id]')].map((element) => element.getAttribute('data-drawing-node-id') ?? ''));

/** A click on the picture, as a person would do it: the editor then holds it as the selected image. */
function pressOn(element: Element) {
  element.scrollIntoView({ block: 'center', inline: 'nearest' });
  const rect = element.getBoundingClientRect();
  const x = rect.left + rect.width / 2;
  const y = rect.top + rect.height / 2;
  const target = document.elementFromPoint(x, y) ?? element;
  const init = { bubbles: true, cancelable: true, clientX: x, clientY: y, button: 0, pointerId: 1, isPrimary: true, pointerType: 'mouse' };
  target.dispatchEvent(new PointerEvent('pointerdown', { ...init, buttons: 1 }));
  target.dispatchEvent(new MouseEvent('mousedown', { ...init, buttons: 1 }));
  target.dispatchEvent(new PointerEvent('pointerup', { ...init, buttons: 0 }));
  target.dispatchEvent(new MouseEvent('mouseup', { ...init, buttons: 0 }));
  target.dispatchEvent(new MouseEvent('click', { ...init, buttons: 0 }));
}

/**
 * Inserts the agency stamp (with its signature) at the caret and sets it in front of the text, so the
 * text under it stays visible and the picture can be dragged. The title marks it for the program,
 * which puts the current picture in its place in every generated document.
 */
export async function insertAgencyImage(editor: Editor | null, message: InsertAgencyImageMessage): Promise<boolean> {
  if (!editor) return false;
  try {
    const response = await fetch(message.url, { cache: 'no-store' });
    if (!response.ok) throw new Error(`The picture could not be downloaded (${response.status}).`);
    const data = new Uint8Array(await response.arrayBuffer());
    return await insertPicture(editor, data, message);
  } catch (error) {
    postToHost({ type: 'trace', message: `Agency picture was not inserted: ${String(error instanceof Error ? error.message : error)}` });
    return false;
  }
}

async function insertPicture(
  editor: Editor,
  data: Uint8Array,
  message: Pick<InsertAgencyImageMessage, 'widthPoints' | 'heightPoints' | 'title' | 'description'>,
): Promise<boolean> {
  editor.focus();
  const before = drawingIds();
  const inserted = await editor.executeImageCommand({
    type: 'insertImage',
    data,
    mime: 'image/png',
    widthPoints: message.widthPoints,
    heightPoints: message.heightPoints,
    title: message.title,
    description: message.description,
  });
  if (!inserted.ok) {
    postToHost({ type: 'trace', message: `Agency picture was refused: ${inserted.reason}` });
    return false;
  }

  let element: Element | undefined;
  for (let attempt = 0; attempt < 60 && !element; attempt++) {
    await nextFrame();
    element = [...document.querySelectorAll('[data-drawing-node-id]')].find(
      (candidate) => !before.has(candidate.getAttribute('data-drawing-node-id') ?? ''),
    );
  }
  if (!element) return true;

  pressOn(element);
  await nextFrame();
  const selected = editor.getSelectedImage();
  if (!selected || selected.title !== message.title || !selected.canChangeWrap) return true;
  const wrapped = editor.exec({ type: 'setImageWrapType', drawingNodeId: selected.id, target: 'inFront' });
  if (!wrapped.ok) postToHost({ type: 'trace', message: `Agency picture stays in the line: ${wrapped.reason}` });
  return true;
}

/** A blue sample stamp for the editor opened in a plain browser, where there is no program to ask. */
async function sampleStamp(): Promise<Uint8Array> {
  const canvas = document.createElement('canvas');
  canvas.width = 300;
  canvas.height = 300;
  const g = canvas.getContext('2d')!;
  g.strokeStyle = g.fillStyle = 'rgba(30, 60, 190, 0.85)';
  g.lineWidth = 9;
  g.beginPath();
  g.arc(150, 150, 135, 0, Math.PI * 2);
  g.stroke();
  g.font = 'bold 42px Arial';
  g.fillText('AGENCY', 66, 165);
  const blob = await new Promise<Blob>((resolve) => canvas.toBlob((b) => resolve(b!), 'image/png'));
  return new Uint8Array(await blob.arrayBuffer());
}

export function AgencyImageActions({ editor, locale }: { editor: Editor | null; locale: string }) {
  if (!editor) return null;
  const label = labels[locale] ?? labels.en;

  const request = () => {
    if (isHosted()) {
      postToHost({ type: 'agencyImageRequested', kind: 'stamp' });
      return;
    }
    void sampleStamp().then((data) =>
      insertPicture(editor, data, { widthPoints: 113, heightPoints: 113, title: 'AC_AGENCY_STAMP', description: label }),
    );
  };

  return <DocxEditor.Toolbar.Action label={label} icon={<StampIcon />} onSelect={request} />;
}

function StampIcon() {
  return (
    <svg width="18" height="18" viewBox="0 0 18 18" aria-hidden="true" fill="none" stroke="currentColor" strokeWidth="1.5">
      <circle cx="9" cy="9" r="7.2" />
      <circle cx="9" cy="9" r="4.4" strokeWidth="1.1" />
    </svg>
  );
}
