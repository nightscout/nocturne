import type {
  AlertAcknowledgementOutcome,
  AlertMetPoint,
  AlertPayload as GeneratedAlertPayload,
  ChatAlertDispatch as GeneratedChatAlertDispatch,
  ChatAlertRecipient,
  ChatRelayNoticeDispatch as GeneratedChatRelayNoticeDispatch,
  RelayNoticeKind,
  ChatDisplay,
  ChatAcknowledgeRequest,
  DirectoryCandidate as GeneratedDirectoryCandidate,
  HeartbeatRequest,
  MarkDeliveredRequest,
  MarkFailedRequest,
  PendingLinkResponse,
  ChatActiveAlert,
  V4GlucoseReading,
} from "@nocturne/api-client";
import type { ReaderClock, ReaderDisplay } from "./lib/reader-display.js";

/** The chat account an event came from, checked against the one on the link. */
export interface ChatAccount {
  platform: string;
  platformUserId: string;
}

/** What a link's member reads. `permitted` is false when that member may not read it. */
export type LinkedMemberRead<T> = { permitted: true; data: T } | { permitted: false };

/**
 * Minimal interface matching the NSwag-generated ApiClient shape, whose date-times are ISO 8601
 * strings. Only includes the methods the bot actually uses. The SvelteKit app passes
 * `locals.apiClient` which satisfies this interface.
 */
export interface BotApiClient {
  sensorGlucose: {
    /**
     * The reading that alerts and Nocturne's own screens show as the glucose now, as the member
     * behind the chat link may read it, never as the bot. Null also when the newest reading has no
     * value. Call it on the link's tenant client.
     */
    getLatestAsLinkedMember(
      linkId: string,
      account: ChatAccount,
      signal?: AbortSignal
    ): Promise<LinkedMemberRead<V4GlucoseReading | null>>;
  };
  alerts: {
    /** The active alerts, read as {@link BotApiClient.sensorGlucose} reads the glucose. */
    getActiveAsLinkedMember(
      linkId: string,
      account: ChatAccount,
      signal?: AbortSignal
    ): Promise<LinkedMemberRead<ChatActiveAlert[]>>;
    /**
     * Acknowledges as the member behind the chat link, never as the bot: the API decides on that
     * member's authority whether this stops the alert for everyone or mutes it for them alone. Call
     * it on the link's tenant client.
     */
    acknowledgeAsLinkedMember(
      linkId: string,
      request: ChatAcknowledgeRequest,
      signal?: AbortSignal
    ): Promise<AcknowledgementResult>;
    markDelivered(
      deliveryId: string,
      request: MarkDeliveredRequest,
      signal?: AbortSignal
    ): Promise<void>;
    markFailed(deliveryId: string, request: MarkFailedRequest, signal?: AbortSignal): Promise<void>;
    /** The payload a delivery was dispatched with, read again to send it in another form. */
    getDeliveryPayload(deliveryId: string, signal?: AbortSignal): Promise<GeneratedAlertPayload>;
  };
  directory: {
    /** Returns ALL candidates for a (platform, platformUserId). Returns null on 404. */
    resolve(
      platform: string,
      platformUserId: string,
      signal?: AbortSignal
    ): Promise<DirectoryCandidate[] | null>;

    /**
     * Revoke a link by id, passing the (platform, platformUserId) on the row as a consistency
     * check.
     */
    revokeByPlatformUser(
      linkId: string,
      platform: string,
      platformUserId: string,
      signal?: AbortSignal
    ): Promise<void>;

    /**
     * How the link's member reads glucose and times, or, with `forGroup`, how a group on the site
     * does. Call it on the link's tenant client.
     */
    getLinkDisplay(
      linkId: string,
      platform: string,
      platformUserId: string,
      forGroup?: boolean,
      signal?: AbortSignal
    ): Promise<ChatDisplay>;
  };
  pendingLinks: {
    create(
      platform: string,
      platformUserId: string,
      platformUserName: string | null,
      tenantSlug: string | null,
      source: "connect-slash" | "oauth2-finalize",
      signal?: AbortSignal
    ): Promise<Required<PendingLinkResponse>>;
  };
  system: {
    heartbeat(request: HeartbeatRequest, signal?: AbortSignal): Promise<void>;
  };
}

/**
 * `acknowledged` stopped the alert for everyone, `muted` for the linked member only, and `closed`
 * means it had already ended. `sent_again` answers only a request that says when it was given,
 * which a chat button does not.
 */
export type AcknowledgementOutcome = Exclude<`${AlertAcknowledgementOutcome}`, "sent_again">;

/**
 * An `acknowledged` result names who the API recorded as acknowledging, which is someone other than
 * the tapping user when `alreadyAcknowledged` is set.
 */
export type AcknowledgementResult =
  | {
      outcome: "acknowledged";
      acknowledgedBy: string | null;
      alreadyAcknowledged: boolean;
    }
  | { outcome: "muted" | "closed" };

/**
 * A candidate as the app adapter hands it over: a field the API left out is filled with an empty
 * value.
 */
export type DirectoryCandidate = Required<GeneratedDirectoryCandidate>;

/**
 * The generated payload as the dispatch boundary hands it on. The enum fields are plain strings, so
 * a member this build does not know yet still reaches the card, which degrades it. The strings a
 * card prints are present; the boundary refuses a payload without one.
 */
export type AlertPayload = Omit<
  GeneratedAlertPayload,
  "kind" | "alertType" | "severity" | "metBy" | "outsideSensorRange"
> & {
  kind?: string;
  alertType?: string;
  severity: string;
  outsideSensorRange?: string;
  metBy?: MetPoint[];
} & Required<
    Pick<
      GeneratedAlertPayload,
      "ruleName" | "readingTimestamp" | "excursionId" | "tenantId" | "subjectName"
    >
  >;

/** A met point with its enum fields as plain strings, as the payload's other enum fields are. */
export type MetPoint = Omit<
  AlertMetPoint,
  "kind" | "curve" | "limitFact" | "outsideSensorRange"
> & {
  kind?: string;
  outsideSensorRange?: string;
  curve?: string;
  limitFact?: string;
};

/**
 * What the person an alert goes to may change, all false when they are not known, as in a group;
 * and how they read it.
 */
export type AlertRecipient = Required<
  Omit<ChatAlertRecipient, "profileSource" | "profileApp" | "display">
> & {
  /** Where the therapy profile in use comes from, a plain string as the payload's enum fields are. */
  profileSource?: string;
  profileApp?: string;
  /** Undefined when the server did not send it. */
  display?: ReaderDisplay;
};

/** A message about Nocturne Relay for a fallback channel, as the API posts it. */
export type ChatRelayNoticeDispatch = Required<
  Omit<GeneratedChatRelayNoticeDispatch, "channelType" | "kind" | "timeZone" | "timeFormat">
> & {
  channelType: string;
  kind: RelayNoticeKind;
  clock: ReaderClock;
};

/**
 * The generated dispatch as the dispatch boundary hands it on: every field present, the channel
 * type a plain string as the payload's enum fields are, and the payload an {@link AlertPayload}.
 */
export type ChatAlertDispatch = Required<
  Omit<GeneratedChatAlertDispatch, "channelType" | "payload" | "recipient">
> & {
  channelType: string;
  payload: AlertPayload;
  recipient: AlertRecipient;
};
