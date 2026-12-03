export type PaymentMethod = "QRPH" | "GCASH" | "MAYA" | "CARD";

export type InvoiceCustomerInformation = {
  customerName: string;
  address: string;
  tin: string;
  businessStyle: string;
  statutoryIdNumber: string;
};

export type PaymentIntentRequest = {
  ticketReference?: string;
  plateNumber?: string;
  paymentMethod: PaymentMethod;
  siteGroupId?: string;
  siteId?: string;
  vendorSystemId?: string;
  tariffSnapshotId?: string;
  expectedAmountMinorUnits?: number;
  expectedCurrency?: string;
  statutoryDiscountDecisionCommandId?: string;
  statutoryDiscountPayableBasisApplicationCommandId?: string;
  invoiceCustomerInformation?: InvoiceCustomerInformation;
  correlationId?: string;
};

export type ParkingSessionResolveRequest = Omit<PaymentIntentRequest, "paymentMethod">;

export type WebPayHandoff = {
  type?: string;
  handoffUrl?: string | null;
  checkoutUrl?: string | null;
  resumePaymentUrl?: string | null;
  qrCodeUrl?: string | null;
  qrPayload?: string | null;
  qrImageUrl?: string | null;
  expiresAt?: string | null;
};

export type WebPayPaymentRecoveryState =
  | "NONE"
  | "RECONCILIATION_REQUIRED"
  | "REPLACEMENT_ALLOWED"
  | "UNAVAILABLE"
  | "EXPIRED";

export type ParkingSessionSummary = {
  siteGroupName?: string | null;
  siteName?: string | null;
  ticketReference?: string | null;
  plateNumber?: string | null;
  entryTime?: string | null;
  exitTime?: string | null;
  currentFeeCalculationTime?: string | null;
  durationParked?: string | null;
  tariffName?: string | null;
  totalFeeMinorUnits?: number | null;
  amountMinorUnits?: number | null;
  originalAmountMinorUnits?: number | null;
  couponAdjustmentMinorUnits?: number | null;
  statutoryAdjustmentMinorUnits?: number | null;
  totalAdjustmentMinorUnits?: number | null;
  couponStatus?: string | null;
  statutoryStatus?: string | null;
  statutoryDiscountStatus?: string | null;
  statutoryDiscountValidationStatus?: string | null;
  currency?: string | null;
  sessionStatus?: string | null;
  parkingStatus?: string | null;
  paymentStatus?: string | null;
  feeValidUntil?: string | null;
  tariffExpiresAt?: string | null;
};

export type WebPayExitInstruction = {
  status?: string | null;
  message?: string | null;
  exitBy?: string | null;
  expiresAt?: string | null;
  laneName?: string | null;
};

export type PaymentIntentResponse = {
  paymentAttemptId: string;
  parkingSessionId: string;
  tariffSnapshotId: string;
  siteGroupId?: string | null;
  siteId?: string | null;
  vendorSystemId?: string | null;
  siteGroupName?: string | null;
  amountMinorUnits: number;
  currency: string;
  paymentMethod: PaymentMethod | string;
  selectedProviderCode?: string;
  fallbackProviderCode?: string | null;
  routingReason?: string;
  status: string;
  handoff?: WebPayHandoff | null;
  recoveryState?: WebPayPaymentRecoveryState | string | null;
  replacementAllowed?: boolean;
  correlationId: string;
  siteName?: string | null;
  ticketReference?: string | null;
  plateNumber?: string | null;
  entryTime?: string | null;
  exitTime?: string | null;
  currentFeeCalculationTime?: string | null;
  durationParked?: string | null;
  tariffName?: string | null;
  totalFeeMinorUnits?: number | null;
  couponAdjustmentMinorUnits?: number | null;
  statutoryAdjustmentMinorUnits?: number | null;
  totalAdjustmentMinorUnits?: number | null;
  couponStatus?: string | null;
  statutoryStatus?: string | null;
  statutoryDiscountStatus?: string | null;
  statutoryDiscountValidationStatus?: string | null;
  feeValidUntil?: string | null;
  tariffExpiresAt?: string | null;
  parkingStatus?: string | null;
  paymentStatus?: string | null;
  sessionSummary?: ParkingSessionSummary | null;
};

export type ParkingSessionResolveResponse = {
  parkingSessionId?: string | null;
  tariffSnapshotId?: string | null;
  sessionFound?: boolean;
  sessionSource?: "LIVE_VENDOR" | "VENDOR_SESSION_PROJECTION" | string;
  degraded?: boolean;
  payableBasisAvailable?: boolean;
  tariffSource?: "LIVE_VENDOR" | "EXITPASS_CONTINUITY" | string | null;
  manualExitRequired?: boolean;
  vehicleTypeCode?: string | null;
  tariffVersion?: string | null;
  siteGroupId?: string | null;
  siteId?: string | null;
  vendorSystemId?: string | null;
  siteGroupName?: string | null;
  amountMinorUnits?: number | null;
  customerInformationSubmitted?: boolean | null;
  originalAmountMinorUnits?: number | null;
  couponAdjustmentMinorUnits?: number | null;
  statutoryAdjustmentMinorUnits?: number | null;
  totalAdjustmentMinorUnits?: number | null;
  couponStatus?: string | null;
  statutoryStatus?: string | null;
  statutoryDiscountStatus?: string | null;
  statutoryDiscountValidationStatus?: string | null;
  currency?: string | null;
  paymentMethod?: string | null;
  paymentProvider?: string | null;
  paymentReference?: string | null;
  paymentTime?: string | null;
  correlationId: string;
  siteName?: string | null;
  ticketReference?: string | null;
  plateNumber?: string | null;
  entryTime?: string | null;
  exitTime?: string | null;
  currentFeeCalculationTime?: string | null;
  durationParked?: string | null;
  tariffName?: string | null;
  totalFeeMinorUnits?: number | null;
  parkingStatus?: string | null;
  paymentStatus?: string | null;
  feeValidUntil?: string | null;
  vendorSessionProjectionId?: string | null;
  projectionStatus?: string | null;
  projectionLastRefreshedAt?: string | null;
  projectionFreshnessAgeSeconds?: number | null;
  tariffExpiresAt?: string | null;
  sessionSummary?: ParkingSessionSummary | null;
  exitInstruction?: WebPayExitInstruction | null;
  exitAuthorizationStatus?: string | null;
  exitAuthorizationExpiresAt?: string | null;
  exitBy?: string | null;
};

export type WebPayPaymentAttemptStatusResponse = ParkingSessionResolveResponse & {
  paymentAttemptId: string;
  selectedProviderCode?: string | null;
  paymentMethod?: PaymentMethod | string | null;
  handoff?: WebPayHandoff | null;
  recoveryState?: WebPayPaymentRecoveryState | string | null;
  replacementAllowed?: boolean;
  exitAuthorizationId?: string | null;
};

export type SalesInvoicePresentationRow = {
  key?: string | null;
  label?: string | null;
  displayValue?: string | number | null;
  value?: string | number | null;
  rawValue?: string | number | null;
  valueKind?: string | null;
  posture?: string | null;
};

export type SalesInvoicePresentationSection = {
  key?: string | null;
  name?: string | null;
  label?: string | null;
  title?: string | null;
  rows?: SalesInvoicePresentationRow[] | null;
};

export type SalesInvoicePresentationDocument = {
  documentTitle?: string | null;
  renderFormat?: string | null;
  presentationVersion?: string | null;
  templateVersion?: string | null;
  sections?: SalesInvoicePresentationSection[] | null;
};

export type SalesInvoiceAuthoritativePresentation = {
  presentation?: SalesInvoicePresentationDocument | null;
  canonicalText?: string | null;
  canonicalTextAuthority?: string | null;
  canonicalTextHash?: string | null;
  presentationVersion?: string | null;
  templateVersion?: string | null;
  contentType?: string | null;
  fiscalDocumentId?: string | null;
  fiscalDocumentNumber?: string | null;
  [key: string]: unknown;
};

export type WebPayReceiptPresentationResponse = {
  paymentAttemptId?: string | null;
  paymentConfirmationId?: string | null;
  fiscalIssuanceReferenceId: string;
  fiscalIssuanceState: string;
  posFiscalDocumentId: string;
  fiscalDocumentNumber?: string | null;
  fiscalDocumentStatus?: string | null;
  receiptAvailabilityState: string;
  presentationVersion?: string | null;
  templateVersion?: string | null;
  contentType?: string | null;
  authoritativePresentation: SalesInvoiceAuthoritativePresentation;
  voidStatus?: string | null;
  voidReasonCode?: string | null;
  voidedAt?: string | null;
  createdAt: string;
  updatedAt: string;
  correlationId: string;
};

export type CustomerDigitalSalesInvoiceResponse = {
  fiscalDocumentNumber?: string | null;
  presentation: SalesInvoicePresentationDocument;
  canonicalText: string;
};

export type ApiError = {
  errorCode?: string;
  message?: string;
  retryable?: boolean;
  correlationId?: string;
  parkingSessionId?: string;
  paymentAttemptId?: string;
  status?: string;
  handoff?: WebPayHandoff | null;
  handoffUrl?: string | null;
  checkoutUrl?: string | null;
  resumePaymentUrl?: string | null;
  statusUrl?: string | null;
  checkStatusUrl?: string | null;
  paymentMethod?: PaymentMethod | string;
  selectedProviderCode?: string | null;
  fallbackProviderCode?: string | null;
  providerProduct?: string | null;
  providerSessionId?: string | null;
  recoveryState?: WebPayPaymentRecoveryState | string | null;
  replacementAllowed?: boolean;
  amountMinorUnits?: number | null;
  currency?: string | null;
  siteName?: string | null;
  ticketReference?: string | null;
  plateNumber?: string | null;
};

export type StatutoryDiscountEntitlementType = "SENIOR_CITIZEN" | "PWD";

export type WebPayStatutoryDiscountAvailabilityEvidenceRequirement = {
  evidenceType: string;
  requirementStatus: string;
  safeRequirementLabel: string;
  safeRequirementNotes?: string | null;
};

export type WebPayStatutoryDiscountAvailabilityResponse = {
  requestReference: string;
  parkingSessionId: string;
  siteId?: string | null;
  siteGroupId?: string | null;
  jurisdictionId?: string | null;
  jurisdictionCode?: string | null;
  jurisdictionDisplayName?: string | null;
  availabilityStatus: string;
  statutoryParkingBenefitAvailable: boolean;
  coveredEntitlementTypes: StatutoryDiscountEntitlementType[];
  requestedEntitlementType?: string | null;
  policyVersionId?: string | null;
  policyCode?: string | null;
  policyVersion?: string | null;
  policyDisplayName?: string | null;
  verificationStatus?: string | null;
  publicationStatus?: string | null;
  residencyRequirement?: string | null;
  safeReasonCode?: string | null;
  retryable: boolean;
  remediationAction: string;
  requiredEvidenceTypes: WebPayStatutoryDiscountAvailabilityEvidenceRequirement[];
  correlationId: string;
};

export type WebPayStatutoryDiscountPendingLifecycleLookupMode =
  | "PARKING_SESSION_ID"
  | "TICKET_REFERENCE"
  | "PLATE_NUMBER";

export type WebPayStatutoryDiscountPendingLifecycleRediscoveryRequest = {
  lookupMode: WebPayStatutoryDiscountPendingLifecycleLookupMode;
  parkingSessionId?: string | null;
  siteId: string;
  siteGroupId: string;
  ticketReference?: string | null;
  plateNumber?: string | null;
  vendorSystemId?: string | null;
  entitlementType?: StatutoryDiscountEntitlementType | null;
};

export type WebPayStatutoryDiscountPendingLifecycleRediscoveryClassification =
  | "FOUND"
  | "NOT_FOUND"
  | "NO_ACTIVE_LIFECYCLE"
  | "AMBIGUOUS_SESSION"
  | "SOURCE_UNAVAILABLE"
  | "MALFORMED_AUTHORITATIVE_STATE"
  | "ACCESS_DENIED"
  | "UNEXPECTED_FAILURE";

export type WebPayStatutoryDiscountPendingLifecycleRediscoveryResponse = {
  classification: WebPayStatutoryDiscountPendingLifecycleRediscoveryClassification | string;
  statutoryDecisionId?: string | null;
  statutoryDecisionCommandId?: string | null;
  requestReference?: string | null;
  entitlementType?: string | null;
  decisionStatus?: string | null;
  payableBasisStatus?: string | null;
  parkingSessionId?: string | null;
  siteId?: string | null;
  siteGroupId?: string | null;
  opaqueContinuationReference?: string | null;
  opaqueContinuationUrl?: string | null;
  lifecycleState: string;
  retryable: boolean;
  correlationId: string;
  createdAt?: string | null;
  updatedAt?: string | null;
  submittedAt?: string | null;
  decidedAt?: string | null;
  reviewedAt?: string | null;
};

export type WebPayStatutoryDiscountDecisionRequest = {
  requestReference: string;
  parkingSessionId: string;
  siteId?: string | null;
  siteGroupId?: string | null;
  ticketReference?: string | null;
  plateNumber?: string | null;
  entitlementType: StatutoryDiscountEntitlementType;
  idControlReference?: string;
  maskedIdReference: string;
  evidenceCaptureRequested: boolean;
  requesterAttestation: boolean;
  attestationNotes?: string | null;
  originalTariffSnapshotId?: string | null;
  beneficiaryResidencySatisfied?: boolean | null;
};

export type WebPayStatutoryDiscountApplicationRequest = {
  requestReference: string;
  parkingSessionId: string;
  siteId?: string | null;
  siteGroupId?: string | null;
  entitlementType: StatutoryDiscountEntitlementType;
  originalTariffSnapshotId?: string | null;
};

export type WebPayZeroPayableStatutoryFinalityResponse = {
  parkingSessionId: string;
  statutoryDiscountDecisionCommandId: string;
  statutoryDiscountPayableBasisApplicationCommandId: string;
  statutoryDiscountValidationId: string;
  appliedPolicyReferenceId: string;
  originalTariffSnapshotId: string;
  appliedTariffSnapshotId: string;
  siteId: string;
  siteGroupId: string;
  entitlementType: string;
  benefitType: string;
  originalAmountMinorUnits: number;
  statutoryWaiverAmountMinorUnits: number;
  vatAmountMinorUnits: number;
  finalPayableAmountMinorUnits: number;
  currency: string;
  sourceChannel: string;
  decidedAt: string;
  appliedAt: string;
  correlationId: string;
  finalityState: string;
};

export type WebPayZeroPayableFiscalCompletionResponse = {
  fiscalIssuanceReferenceId: string;
  fiscalPrerequisiteSatisfied: boolean;
  posServerCallAttempted: boolean;
  fiscalIssuanceState: string;
  posServerFiscalDocumentId?: string | null;
  fiscalDocumentNumber?: string | null;
  electronicJournalEventReference?: string | null;
  completionBasis: string;
  completionAuthorityReferenceId?: string | null;
  safeErrorCode?: string | null;
};

export type WebPayCompletionAuthorityResponse = {
  completionBasis: string;
  authorityState: string;
  durableSourceReferenceId: string;
  parkingSessionId: string;
  tariffSnapshotId: string;
};

export type WebPayExitAuthorizationEligibilityResponse = {
  completionAuthorityEligible: boolean;
  exitAuthorizationIssuanceAllowed: boolean;
  status: string;
  blockedReason?: string | null;
  completionBasis: string;
};

export type WebPayStatutoryExitAuthorizationResponse = {
  exitAuthorizationId: string;
  parkingSessionId: string;
  tariffSnapshotId: string;
  completionBasis: string;
  authorizationStatus: string;
  issuedAt: string;
  expirationTimestamp: string;
};

export type WebPayStatutoryDiscountDecisionResponse = {
  statutoryDiscountDecisionCommandId: string;
  requestReference: string;
  statutoryDiscountPayableBasisApplicationCommandId?: string | null;
  statutoryDiscountValidationId?: string | null;
  parkingSessionId: string;
  siteId?: string | null;
  siteGroupId?: string | null;
  entitlementType: string;
  decisionCommandStatus: string;
  decisionResultStatus?: string | null;
  applicationCommandStatus: string;
  applicationResultClassification: string;
  payableBasisReady: boolean;
  payableBasisReadinessStatus: string;
  payableBasisReadinessAction?: string | null;
  originalTariffSnapshotId?: string | null;
  appliedTariffSnapshotId?: string | null;
  originalAmountMinorUnits?: number | null;
  vatExclusiveBasisAmountMinorUnits?: number | null;
  vatAmountMinorUnits?: number | null;
  originalVatAmountMinorUnits?: number | null;
  finalVatableSalesMinorUnits?: number | null;
  finalVatAmountMinorUnits?: number | null;
  discountPercentageBasisPoints?: number | null;
  benefitType?: string | null;
  ordinanceReference?: string | null;
  vatTreatment?: string | null;
  statutoryDiscountAmountMinorUnits?: number | null;
  finalPayableAmountMinorUnits?: number | null;
  currency?: string | null;
  retryable: boolean;
  recoveryClassification: string;
  recoveryAction?: string | null;
  safeErrorCode?: string | null;
  overallResultClassification: string;
  oneShotComplete: boolean;
  correlationId: string;
  createdAt: string;
  decidedAt?: string | null;
  appliedAt?: string | null;
  zeroPayableStatutoryFinality?: WebPayZeroPayableStatutoryFinalityResponse | null;
  completionAuthority?: WebPayCompletionAuthorityResponse | null;
  exitAuthorizationEligibility?: WebPayExitAuthorizationEligibilityResponse | null;
  zeroPayableFiscalCompletion?: WebPayZeroPayableFiscalCompletionResponse | null;
  exitAuthorization?: WebPayStatutoryExitAuthorizationResponse | null;
};

export type WebPayStatutoryEvidenceLifecycleState =
  | "NOT_REQUIRED"
  | "REQUIRED_NOT_STARTED"
  | "ITEM_CREATED"
  | "UPLOAD_SESSION_AVAILABLE"
  | "UPLOAD_IN_PROGRESS"
  | "VALIDATION_PENDING"
  | "VALIDATION_FAILED"
  | "SCAN_PENDING"
  | "SCAN_RETRYABLE"
  | "SCAN_FAILED"
  | "MALWARE_DETECTED"
  | "NOT_REVIEWABLE"
  | "REVIEWABLE"
  | "REVIEW_PENDING"
  | "APPROVED"
  | "REJECTED"
  | "APPLIED"
  | "UNKNOWN_FAIL_CLOSED";

export type WebPayStatutoryEvidenceChannelResponse = {
  classification: string;
  retryable: boolean;
  errorCode?: string | null;
  correlationId: string;
  evidenceRequired: boolean;
  evidenceSetReference?: string | null;
  evidenceItemReference?: string | null;
  allowedContentTypes: string[];
  maximumContentLengthBytes: number;
  maximumImageWidth?: number | null;
  maximumImageHeight?: number | null;
  maximumImagePixelCount?: number | null;
  requiredDocumentType?: string | null;
  requiredItemRole?: string | null;
  lifecycleClassification: WebPayStatutoryEvidenceLifecycleState | string;
  replacementPosture: string;
  readyForReview: boolean;
  blockingReasonCode?: string | null;
  evaluatedAt?: string | null;
};

export type WebPayStatutoryEvidenceUploadSessionResponse = {
  classification: string;
  retryable: boolean;
  errorCode?: string | null;
  correlationId: string;
  opaqueUploadSessionReference?: string | null;
  method?: string | null;
  expiresAt?: string | null;
  acceptedContentType?: string | null;
  maximumContentLengthBytes?: number | null;
};

export type ActivePaymentAttemptState = {
  kind: "active-payment-attempt";
  message: string;
  errorCode?: string;
  retryable?: boolean;
  correlationId?: string;
  parkingSessionId?: string;
  paymentAttemptId?: string;
  providerSessionId?: string | null;
  status?: string;
  handoff?: WebPayHandoff | null;
  statusUrl?: string | null;
  checkStatusUrl?: string | null;
  paymentMethod?: PaymentMethod | string;
  selectedProviderCode?: string | null;
  fallbackProviderCode?: string | null;
  providerProduct?: string | null;
  recoveryState?: WebPayPaymentRecoveryState | string | null;
  replacementAllowed?: boolean;
  amountMinorUnits?: number | null;
  currency?: string | null;
  siteName?: string | null;
  ticketReference?: string | null;
  plateNumber?: string | null;
};
