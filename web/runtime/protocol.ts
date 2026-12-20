import Type, { type Static } from 'typebox';
import { Check } from 'typebox/value';

const nonEmpty = Type.String({ minLength: 1 });
const correlationId = Type.Integer({ minimum: 1, maximum: Number.MAX_SAFE_INTEGER });
const call = { documentId: nonEmpty, name: nonEmpty, id: correlationId };
const strict = { additionalProperties: false };
const ticket = Type.String({ pattern: '^[a-f0-9]{32}$', maxLength: 32 });
const binaryAsset = { binary: Type.Literal('asset'), data: ticket };
const maxInlineBytes = 512 * 1024;
const binaryInline = { binary: Type.Literal('base64'), data: Type.String({ maxLength: 4 * Math.ceil(maxInlineBytes / 3) }) };

// Mirrors the host-to-page variants of Sharpite.Envelope. The application
// contract determines the payload type for a call, request or event.
const hostMessage = Type.Union([
  Type.Object({ ...call, kind: Type.Literal('upload'), data: ticket }, strict),
  Type.Object({ ...call, kind: Type.Literal('reply'), data: Type.Unknown() }, strict),
  Type.Object({
    ...call, kind: Type.Literal('reply'), error: Type.Literal('binding_error'),
    data: Type.Object({ type: nonEmpty, code: nonEmpty, message: Type.String(), details: Type.Unknown() }, strict),
  }, strict),
  Type.Object({ ...call, kind: Type.Literal('reply'), error: Type.String({ minLength: 1, pattern: '^(?!binding_error$)' }) }, strict),
  Type.Object({ ...call, kind: Type.Literal('stream-item'), sequence: correlationId, data: Type.Unknown() }, strict),
  Type.Object({ ...call, kind: Type.Literal('reply'), ...binaryAsset }, strict),
  Type.Object({ ...call, kind: Type.Literal('reply'), ...binaryInline }, strict),
  Type.Object({ ...call, kind: Type.Literal('stream-item'), sequence: correlationId, ...binaryAsset }, strict),
  Type.Object({ ...call, kind: Type.Literal('stream-item'), sequence: correlationId, ...binaryInline }, strict),
  Type.Object({ ...call, kind: Type.Literal('request'), data: Type.Unknown() }, strict),
  Type.Object({
    documentId: nonEmpty, kind: Type.Literal('maximize-hover'), id: Type.Literal(0),
    name: Type.Union([Type.Literal('enter'), Type.Literal('leave')]),
  }, strict),
  Type.Object({
    documentId: nonEmpty, kind: Type.Literal('window-controls'), id: Type.Literal(0),
    name: Type.Literal(''), data: Type.Boolean(),
  }, strict),
  Type.Object({
    documentId: nonEmpty, kind: Type.Literal('event'), id: Type.Literal(0),
    name: nonEmpty, data: Type.Unknown(),
  }, strict),
  Type.Object({
    documentId: nonEmpty, kind: Type.Union([Type.Literal('navigate'), Type.Literal('razor')]),
    id: Type.Literal(0), name: Type.Literal(''), data: Type.String(),
  }, strict),
]);

export type HostMessage = Static<typeof hostMessage>;

export function readHostMessage(text: unknown): HostMessage | undefined {
  if (!Check(nonEmpty, text)) return;
  let value: unknown;
  try { value = JSON.parse(text); }
  catch { return; }
  return Check(hostMessage, value) ? value : undefined;
}
