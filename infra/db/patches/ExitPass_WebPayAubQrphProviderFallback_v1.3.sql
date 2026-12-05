-- ExitPass v1.3 WebPay-only AUB QRPh provider binding and fallback readiness.
-- This patch does not alter existing provider orders. It activates the approved
-- TEST rail, establishes the administrator-managed default order, and records
-- provider dispatch certainty before any new provider request is sent.

BEGIN;

ALTER TABLE payments.provider_sessions
    ADD COLUMN IF NOT EXISTS parking_session_id uuid,
    ADD COLUMN IF NOT EXISTS merchant_profile_code varchar(64),
    ADD COLUMN IF NOT EXISTS provider_environment varchar(32),
    ADD COLUMN IF NOT EXISTS merchant_order_reference varchar(128),
    ADD COLUMN IF NOT EXISTS routing_policy_id uuid,
    ADD COLUMN IF NOT EXISTS fallback_provider_code varchar(64),
    ADD COLUMN IF NOT EXISTS qr_image_url text,
    ADD COLUMN IF NOT EXISTS request_payload_json jsonb NOT NULL DEFAULT '{}'::jsonb,
    ADD COLUMN IF NOT EXISTS response_payload_json jsonb NOT NULL DEFAULT '{}'::jsonb,
    ADD COLUMN IF NOT EXISTS dispatch_state varchar(32) NOT NULL DEFAULT 'NOT_DISPATCHED';

ALTER TABLE payments.provider_callbacks
    ADD COLUMN IF NOT EXISTS payload_body text,
    ADD COLUMN IF NOT EXISTS headers_json jsonb;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'ck_provider_sessions__dispatch_state'
          AND conrelid = 'payments.provider_sessions'::regclass
    ) THEN
        ALTER TABLE payments.provider_sessions
            ADD CONSTRAINT ck_provider_sessions__dispatch_state
            CHECK (dispatch_state IN ('NOT_DISPATCHED', 'DISPATCHING', 'DISPATCH_CONFIRMED'));
    END IF;
END
$$;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM pg_constraint
        WHERE conname = 'fk_provider_sessions__parking_session_id'
          AND conrelid = 'payments.provider_sessions'::regclass
    ) THEN
        ALTER TABLE payments.provider_sessions
            ADD CONSTRAINT fk_provider_sessions__parking_session_id
            FOREIGN KEY (parking_session_id)
            REFERENCES core.parking_sessions(parking_session_id)
            DEFERRABLE INITIALLY IMMEDIATE;
    END IF;
END
$$;

CREATE UNIQUE INDEX IF NOT EXISTS ux_provider_sessions__one_collectible_path_by_attempt
    ON payments.provider_sessions (payment_attempt_id)
    WHERE session_status IN ('CREATED', 'ACTIVE', 'PENDING');

COMMENT ON COLUMN payments.provider_sessions.merchant_profile_code IS
    'Merchant profile selected and durably bound before provider dispatch.';
COMMENT ON COLUMN payments.provider_sessions.provider_environment IS
    'Provider environment selected and durably bound before provider dispatch.';
COMMENT ON COLUMN payments.provider_sessions.merchant_order_reference IS
    'Merchant order reference selected and durably bound before provider dispatch.';
COMMENT ON COLUMN payments.provider_sessions.routing_policy_id IS
    'Routing policy snapshot that selected this provider session.';
COMMENT ON COLUMN payments.provider_sessions.fallback_provider_code IS
    'Configured secondary provider snapshot; it never authorizes blind replacement.';
COMMENT ON COLUMN payments.provider_sessions.dispatch_state IS
    'Durable dispatch certainty boundary used to prevent duplicate collectible orders.';
COMMENT ON COLUMN payments.provider_sessions.qr_image_url IS
    'Provider-issued HTTPS QR image URL where available.';
COMMENT ON COLUMN payments.provider_sessions.request_payload_json IS
    'Bounded provider request evidence retained for reconciliation; private key material is never stored.';
COMMENT ON COLUMN payments.provider_sessions.response_payload_json IS
    'Bounded signed provider response evidence retained with all returned signed fields.';
COMMENT ON COLUMN payments.provider_sessions.parking_session_id IS
    'Parking session bound before provider dispatch for durable callback finality.';
COMMENT ON COLUMN payments.provider_callbacks.payload_body IS
    'Exact bounded provider callback body retained for signature re-verification and audit.';
COMMENT ON COLUMN payments.provider_callbacks.headers_json IS
    'Exact bounded serialized provider callback headers retained for audit and re-verification.';

DO $$
DECLARE
    v_legacy_id uuid;
    v_canonical_id uuid;
    v_legacy_provider text;
    v_legacy_type text;
    v_legacy_currency text;
    v_canonical_provider text;
    v_canonical_type text;
    v_canonical_currency text;
BEGIN
    SELECT payment_rail_id, provider_code, rail_type, supported_currency_code
    INTO v_legacy_id, v_legacy_provider, v_legacy_type, v_legacy_currency
    FROM payments.payment_rails
    WHERE rail_code = 'AUB_QRPH_DEV';

    SELECT payment_rail_id, provider_code, rail_type, supported_currency_code
    INTO v_canonical_id, v_canonical_provider, v_canonical_type, v_canonical_currency
    FROM payments.payment_rails
    WHERE rail_code = 'AUB_QRPH';

    IF v_legacy_id IS NOT NULL AND v_canonical_id IS NOT NULL THEN
        RAISE EXCEPTION
            'Conflicting AUB QRPh rails exist: AUB_QRPH_DEV payment_rail_id=% and AUB_QRPH payment_rail_id=%',
            v_legacy_id,
            v_canonical_id;
    END IF;

    IF v_legacy_id IS NOT NULL AND (
        v_legacy_provider IS DISTINCT FROM 'AUB' OR
        v_legacy_type IS DISTINCT FROM 'QRPH' OR
        v_legacy_currency IS DISTINCT FROM 'PHP'
    ) THEN
        RAISE EXCEPTION
            'Legacy AUB_QRPH_DEV rail % has unexpected identity provider=% type=% currency=%',
            v_legacy_id,
            v_legacy_provider,
            v_legacy_type,
            v_legacy_currency;
    END IF;

    IF v_canonical_id IS NOT NULL AND (
        v_canonical_provider IS DISTINCT FROM 'AUB' OR
        v_canonical_type IS DISTINCT FROM 'QRPH' OR
        v_canonical_currency IS DISTINCT FROM 'PHP'
    ) THEN
        RAISE EXCEPTION
            'Canonical AUB_QRPH rail % has unexpected identity provider=% type=% currency=%',
            v_canonical_id,
            v_canonical_provider,
            v_canonical_type,
            v_canonical_currency;
    END IF;
END
$$;

UPDATE payments.payment_rails
SET rail_code = 'AUB_QRPH',
    rail_name = 'AUB QRPh',
    configuration_ref = 'Payments:Providers:AubQrph',
    updated_at = now(),
    row_version = row_version + 1
WHERE rail_code = 'AUB_QRPH_DEV';

INSERT INTO payments.payment_rails (
    payment_rail_id,
    rail_code,
    rail_name,
    provider_code,
    rail_type,
    supported_currency_code,
    rail_status,
    is_primary,
    is_fallback,
    provider_profile_ref,
    configuration_ref,
    effective_from,
    effective_to,
    created_at,
    updated_at,
    row_version
)
SELECT
    '4128af61-d576-51b2-b087-c8f1cbb462ff',
    'AUB_QRPH',
    'AUB QRPh',
    'AUB',
    'QRPH',
    'PHP',
    'ACTIVE',
    false,
    true,
    'AUB_DEV',
    'Payments:Providers:AubQrph',
    now() - interval '1 day',
    NULL,
    now(),
    now(),
    1
WHERE NOT EXISTS (
    SELECT 1
    FROM payments.payment_rails
    WHERE rail_code = 'AUB_QRPH'
);

UPDATE payments.payment_rails
SET rail_name = 'AUB QRPh',
    rail_status = 'ACTIVE',
    is_primary = false,
    is_fallback = true,
    configuration_ref = 'Payments:Providers:AubQrph',
    effective_to = NULL,
    updated_at = now(),
    row_version = row_version + 1
WHERE rail_code = 'AUB_QRPH'
  AND (
      rail_name IS DISTINCT FROM 'AUB QRPh'
      OR rail_status IS DISTINCT FROM 'ACTIVE'
      OR is_primary IS DISTINCT FROM false
      OR is_fallback IS DISTINCT FROM true
      OR configuration_ref IS DISTINCT FROM 'Payments:Providers:AubQrph'
      OR effective_to IS NOT NULL
  );

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM payments.payment_rails
        WHERE rail_code = 'AUB_QRPH'
          AND provider_code = 'AUB'
          AND rail_type = 'QRPH'
          AND supported_currency_code = 'PHP'
          AND rail_status = 'ACTIVE'
    ) THEN
        RAISE EXCEPTION 'AUB_QRPH payment rail was not established';
    END IF;
END
$$;

INSERT INTO payments.payment_provider_routing_policies (
    payment_routing_policy_id,
    payment_method_code,
    primary_provider_code,
    fallback_provider_code,
    currency_code,
    is_enabled,
    primary_provider_enabled,
    fallback_provider_enabled,
    effective_from,
    effective_until,
    created_at,
    updated_at,
    row_version
)
SELECT
    '12000000-0000-0000-0000-000000000301',
    'QRPH',
    'PAYMONGO',
    'AUB',
    'PHP',
    true,
    true,
    true,
    '2026-01-01T00:00:00Z',
    NULL,
    now(),
    now(),
    1
WHERE NOT EXISTS (
    SELECT 1
    FROM payments.payment_provider_routing_policies
    WHERE site_id IS NULL
      AND site_group_id IS NULL
      AND payment_method_code = 'QRPH'
      AND currency_code = 'PHP'
      AND min_amount_minor_units IS NULL
      AND max_amount_minor_units IS NULL
);

UPDATE payments.payment_provider_routing_policies
SET primary_provider_code = 'PAYMONGO',
    fallback_provider_code = 'AUB',
    is_enabled = true,
    primary_provider_enabled = true,
    fallback_provider_enabled = true,
    updated_at = now(),
    row_version = row_version + 1
WHERE site_id IS NULL
  AND site_group_id IS NULL
  AND payment_method_code = 'QRPH'
  AND currency_code = 'PHP'
  AND min_amount_minor_units IS NULL
  AND max_amount_minor_units IS NULL
  -- Initialize only the pre-AUB baseline. Reapplying this patch must preserve
  -- an administrator's saved AUB/PAYMONGO order and any later enablement policy.
  AND primary_provider_code = 'PAYMONGO'
  AND fallback_provider_code IS NULL;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1
        FROM payments.payment_provider_routing_policies
        WHERE site_id IS NULL
          AND site_group_id IS NULL
          AND payment_method_code = 'QRPH'
          AND currency_code = 'PHP'
          AND min_amount_minor_units IS NULL
          AND max_amount_minor_units IS NULL
          AND primary_provider_code IN ('PAYMONGO', 'AUB')
          AND fallback_provider_code IN ('PAYMONGO', 'AUB')
          AND primary_provider_code <> fallback_provider_code
    ) THEN
        RAISE EXCEPTION 'WebPay QRPH PAYMONGO/AUB provider order was not established';
    END IF;
END
$$;

COMMIT;
