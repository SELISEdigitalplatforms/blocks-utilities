/**
 * The subscriber identity every financial document for an organization is addressed to.
 *
 * Read once when a customer reaches billing, and again after a write, so the form and the documents
 * cannot disagree about what was saved.
 */
export interface BillingAddress {
  line1?: string | null;
  line2?: string | null;
  city?: string | null;
  region?: string | null;
  postalCode?: string | null;
  /** ISO 3166-1 alpha-2. */
  countryCode?: string | null;
}

export interface SubscriptionBillingProfile {
  organizationId: string;
  legalName: string;
  displayName?: string | null;
  billingContactName: string;
  billingContactEmail: string;
  /** BCP-47 tag the billing contact's notification emails are sent in; null means en-US. */
  billingContactLanguage?: string | null;
  address?: BillingAddress | null;
  taxRegistrationId?: string | null;
  /** Assigned on the organization's first document and printed on every one after; null until then. */
  customerNumber?: string | null;
  /**
   * Whether a paid subscription may start. False is not an error state — an organization that has
   * never answered is simply not complete yet.
   */
  isComplete: boolean;
  /**
   * Which required fields are still empty, named so a form can highlight the inputs rather than
   * showing a message it has to parse.
   */
  missingFields: string[];
  lastUpdatedDateUtc?: string | null;
}

export interface UpdateBillingProfileRequest {
  legalName: string;
  displayName?: string | null;
  billingContactName: string;
  billingContactEmail: string;
  billingContactLanguage?: string | null;
  address?: BillingAddress | null;
  taxRegistrationId?: string | null;
  /** Console only; the server honours it for nobody else. */
  organizationId?: string;
}

/**
 * Who the tenant issues its documents under: the seller, as opposed to the buyer above.
 *
 * Stored per tenant rather than configured for the deployment, because an invoice names a seller in
 * law. `isInheritedFromConfiguration` says the tenant has never set one and is currently issuing
 * under the deployment-wide fallback — which every other tenant is also using, and which is the one
 * thing a console showing these values has to make visible.
 */
/** Names the two providers this build can route a subscription charge through. */
export type SubscriptionPaymentProviderName = "STRIPE" | "ADYEN-ONLINE";

/**
 * Whether a provider is actually usable for a new subscription right now — see the server's
 * `SubscriptionPaymentProviderReadiness` enum, which this mirrors exactly.
 */
export type SubscriptionPaymentProviderStatus =
  | "Ready"
  | "Unsupported"
  | "NotConfigured"
  | "Disabled"
  | "Misconfigured"
  | "CredentialsUnavailable";

/** One provider's readiness, as rendered on the merchant-profile page's two selection cards. */
export interface SubscriptionMerchantProfilePaymentProvider {
  name: SubscriptionPaymentProviderName;
  status: SubscriptionPaymentProviderStatus;
}

export interface SubscriptionMerchantProfile {
  legalName: string;
  displayName?: string | null;
  address?: BillingAddress | null;
  taxRegistrationId?: string | null;
  supportEmail?: string | null;
  paymentInstructions?: string | null;
  /** The storage id an upload returned, or null for the text-only letterhead. */
  logoFileId?: string | null;
  /** Normalized six-digit hex with a leading '#'. Null renders the shared default palette. */
  primaryColor?: string | null;
  /** Normalized six-digit hex with a leading '#'. Null renders the shared default palette. */
  accentColor?: string | null;
  isComplete: boolean;
  missingFields: string[];
  isInheritedFromConfiguration: boolean;
  lastUpdatedDateUtc?: string | null;
  /**
   * The provider new subscriptions will be routed through — the stored value, or `STRIPE` for a
   * tenant that has never saved one.
   */
  paymentProviderName: SubscriptionPaymentProviderName;
  /** Whether {@link paymentProviderName} is actually usable for a new subscription right now. */
  paymentProviderStatus: SubscriptionPaymentProviderStatus;
  /** Readiness for every provider this build supports, independent of which one is selected. */
  paymentProviders: SubscriptionMerchantProfilePaymentProvider[];
}

export interface UpdateMerchantProfileRequest {
  legalName: string;
  displayName?: string | null;
  address?: BillingAddress | null;
  taxRegistrationId?: string | null;
  supportEmail?: string | null;
  paymentInstructions?: string | null;
  logoFileId?: string | null;
  /** A six-digit hex color, with or without the leading '#'. Null clears it back to the default. */
  primaryColor?: string | null;
  /** A six-digit hex color, with or without the leading '#'. Null clears it back to the default. */
  accentColor?: string | null;
  /** Required: the console never submits a blank value. */
  paymentProviderName: SubscriptionPaymentProviderName;
}

export type FinancialDocumentType = "Invoice" | "TrialInvoice" | "CreditNote";

export type FinancialDocumentPaymentStatus = "Paid" | "Unpaid";

export type FinancialDocumentStatus = "Issued" | "PartiallyRefunded" | "Refunded";

/**
 * Every figure on a document, in minor units.
 *
 * Each discount source is separate on purpose. "Something came off" cannot be turned back into
 * "the yearly price gave 8% and the coupon gave nothing", and which of them it was is what somebody
 * reconciling an old invoice is actually asking.
 */
export interface FinancialDocumentAmounts {
  grossSubtotalMinor: number;
  automaticDiscountMinor: number;
  quantityDiscountMinor: number;
  promotionalDiscountMinor: number;
  netSubtotalMinor: number;
  taxRateBasisPoints?: number | null;
  taxMode?: string | null;
  taxAmountMinor: number;
  /** Banked credit spent against this document. A deduction below tax, not a discount. */
  creditAppliedMinor: number;
  /** CHF 0.50 rounding of the amount paid (spec 012); paid minus exact. Absent on older documents. */
  roundingAdjustmentMinor?: number | null;
  totalMinor: number;
  automaticDiscountBasisPoints?: number | null;
  quantityDiscountBasisPoints?: number | null;
  discountCombination?: string | null;
  promotionCode?: string | null;
}

/** One side of a plan or quantity change, priced as its own period and then prorated. */
export interface FinancialDocumentSettlementSide {
  grossAmountMinor: number;
  builtInDiscountMinor: number;
  promotionalDiscountMinor: number;
  taxAmountMinor: number;
  periodTotalMinor: number;
  proratedValueMinor: number;
}

/**
 * How a mid-period change was settled.
 *
 * Present only on a plan or quantity change, whose amount is a subtraction between two prorated
 * periods rather than a discounted price — so a single subtotal cannot explain it.
 */
export interface FinancialDocumentSettlement {
  outgoing: FinancialDocumentSettlementSide;
  target: FinancialDocumentSettlementSide;
  creditConsumedMinor: number;
  netSettlementMinor: number;
}

export interface FinancialDocumentLine {
  description: string;
  quantity?: number | null;
  unitAmountMinor?: number | null;
  amountMinor: number;
  itemKey?: string | null;
}

export interface FinancialDocumentTrial {
  startsAtUtc: string;
  endsAtUtc: string;
  requiresPaymentMethod: boolean;
  firstBillingAtUtc?: string | null;
}

export interface SubscriptionFinancialDocument {
  documentId: string;
  documentNumber: string;
  documentType: FinancialDocumentType;
  status: FinancialDocumentStatus;
  paymentStatus: FinancialDocumentPaymentStatus;
  paidAtUtc?: string | null;
  paymentReference?: string | null;
  organizationId: string;
  /** How the subscription is collected; {@link paymentStatus} says whether this document is paid. */
  collectionMethod?: "AutomaticCharge" | "OfflineInvoice";
  issuedAtUtc: string;
  subscriptionId: string;
  currencyCode: string;
  planCode: string;
  planName: string;
  periodStartUtc?: string | null;
  periodEndUtc?: string | null;
  /** Calendar dates in the subscriber's own zone, formatted when the document was issued. */
  periodLocalStart?: string | null;
  periodLocalEnd?: string | null;
  timeZoneId?: string | null;
  amounts: FinancialDocumentAmounts;
  settlement?: FinancialDocumentSettlement | null;
  lines: FinancialDocumentLine[];
  trial?: FinancialDocumentTrial | null;
  /**
   * The parties as the document states them, not as the profile stands now. A page rendering
   * "billed to" has to show these, or it will disagree with the PDF the moment somebody edits.
   */
  subscriberLegalName: string;
  billingContactName: string;
  billingContactEmail?: string | null;
  initiatedByName: string;
  initiatedByUserId?: string | null;
  paymentDetailId?: string | null;
  refundId?: string | null;
  originalDocumentId?: string | null;
  originalDocumentNumber?: string | null;
  /** Whether the PDF exists, so a download control can be rendered without probing for a 404. */
  isPdfAvailable: boolean;
  /**
   * Every delivery attempt was spent — not the same question as {@link isPdfAvailable}. A render
   * failure abandons with no PDF; a mail failure can abandon with the PDF already stored and
   * downloadable. {@link lastErrorCode} tells the two apart.
   */
  isAbandoned: boolean;
  /**
   * The last failure's classification. `document_no_recipient` is harmless to resend — nothing
   * was ever sent. `document_mail_outcome_unknown` is not: the first publish may already have
   * reached the subscriber, and resending blind risks a duplicate invoice email.
   */
  lastErrorCode?: string | null;
  pdfContentHash?: string | null;
  downloadUrl: string;
}

export interface ResendFinancialDocumentResponse {
  documentId: string;
  documentNumber: string;
  recipient: string;
  messageId: string;
  resendGeneration: number;
  /** Distinct from a success flag only in what UI copy fits — the mail is sent in all three cases. */
  status: "Queued" | "JoinedPending" | "AwaitingSweep";
}

export interface FinancialDocumentPageInfo {
  pageSize: number;
  hasNextPage: boolean;
  nextCursor?: string | null;
}

export interface SubscriptionFinancialDocumentPage {
  items: SubscriptionFinancialDocument[];
  pageInfo: FinancialDocumentPageInfo;
}

export interface FinancialDocumentQuery {
  pageSize?: number;
  after?: string | null;
  subscriptionId?: string | null;
  documentType?: FinancialDocumentType | null;
  status?: FinancialDocumentStatus | null;
  paymentStatus?: FinancialDocumentPaymentStatus | null;
  issuedFromUtc?: string | null;
  issuedToUtc?: string | null;
  organizationId?: string;
}
