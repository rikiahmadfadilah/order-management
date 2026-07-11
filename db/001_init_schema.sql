-- =====================================================================
-- 001_init_schema.sql
-- Skema database Order Management (PostgreSQL 14+)
--
-- Catatan desain penting:
-- 1. CHECK (stock_quantity >= 0)  -> jaring pengaman terakhir: stock
--    TIDAK PERNAH bisa minus, apapun bug di application layer.
-- 2. PRIMARY KEY di idempotency_keys -> unique constraint yang
--    menyelesaikan race pada idempotent create (Skenario C) di level DB.
-- 3. CHECK pada orders.status -> hanya nilai status yang valid.
-- =====================================================================

CREATE TABLE products (
    id              UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    name            VARCHAR(150)  NOT NULL,
    stock_quantity  INT           NOT NULL CHECK (stock_quantity >= 0),
    price           NUMERIC(18,2) NOT NULL CHECK (price >= 0)
);

CREATE TABLE orders (
    id               UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    customer_id      VARCHAR(100)  NOT NULL,
    shipping_address TEXT          NOT NULL,
    status           VARCHAR(20)   NOT NULL
                     CHECK (status IN ('Pending','Confirmed','Shipped','Delivered','Cancelled')),
    total_amount     NUMERIC(18,2) NOT NULL,
    created_at       TIMESTAMPTZ   NOT NULL DEFAULT now(),
    updated_at       TIMESTAMPTZ   NOT NULL DEFAULT now()
);

CREATE INDEX idx_orders_customer       ON orders (customer_id);
CREATE INDEX idx_orders_status_created ON orders (status, created_at DESC);

CREATE TABLE order_items (
    id         UUID PRIMARY KEY DEFAULT gen_random_uuid(),
    order_id   UUID          NOT NULL REFERENCES orders(id) ON DELETE CASCADE,
    product_id UUID          NOT NULL REFERENCES products(id),
    quantity   INT           NOT NULL CHECK (quantity > 0),
    unit_price NUMERIC(18,2) NOT NULL
);

CREATE INDEX idx_order_items_order ON order_items (order_id);

-- Tabel idempotency: PRIMARY KEY (unique) pada "key" adalah mekanisme
-- utama pencegahan double order. order_id nullable karena baris di-insert
-- di awal transaksi, sebelum order-nya sendiri dibuat.
CREATE TABLE idempotency_keys (
    key          VARCHAR(100) PRIMARY KEY,
    order_id     UUID REFERENCES orders(id),
    payload_hash VARCHAR(64)  NOT NULL,
    created_at   TIMESTAMPTZ  NOT NULL DEFAULT now()
);
