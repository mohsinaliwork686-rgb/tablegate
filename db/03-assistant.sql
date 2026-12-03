-- What an assistant may see: views over the shop's tables, owned by quillbrook_owner, so they read
-- the tables with the owner's rights while tablegate_reader is granted the views and nothing else.
-- A column that isn't in a view doesn't exist for the reader. Personal data is masked inside the
-- view, so the raw value never reaches the reader's query: a filter, a function or an error message
-- only ever sees the mask.

CREATE SCHEMA assistant AUTHORIZATION quillbrook_owner;

SET ROLE quillbrook_owner;

-- a***@mail.example: the first letter and the domain.
CREATE FUNCTION assistant.mask_email(email text) RETURNS text
    LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
    RETURN left(email, 1) || '***@' || split_part(email, '@', 2);

-- 07700 900***: everything but the last three digits.
CREATE FUNCTION assistant.mask_phone(phone text) RETURNS text
    LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
    RETURN left(phone, length(phone) - 3) || '***';

-- Ada S.: the first name and the surname's initial.
CREATE FUNCTION assistant.mask_name(full_name text) RETURNS text
    LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
    RETURN split_part(full_name, ' ', 1) || ' ' || left(split_part(full_name, ' ', -1), 1) || '.';

-- AW1: the postcode's outward code, the area without the street.
CREATE FUNCTION assistant.postcode_area(postcode text) RETURNS text
    LANGUAGE sql IMMUTABLE STRICT PARALLEL SAFE
    RETURN split_part(postcode, ' ', 1);

CREATE VIEW assistant.customers AS
SELECT customer_id,
       assistant.mask_name(full_name) AS name,
       assistant.mask_email(email) AS email,
       assistant.mask_phone(phone) AS phone,
       town,
       assistant.postcode_area(postcode) AS postcode_area,
       club_member,
       marketing_opt_in,
       joined_on
FROM shop.customers;

CREATE VIEW assistant.orders AS
SELECT order_id, customer_id, placed_at, channel, status, total
FROM shop.orders;

CREATE VIEW assistant.order_lines AS
SELECT order_id, line_no, part_id, quantity, unit_price, line_total
FROM shop.order_lines;

CREATE VIEW assistant.parts AS
SELECT part_id, sku, name, category, unit_price, stock_qty, supplier
FROM shop.parts;

CREATE VIEW assistant.repairs AS
SELECT repair_id, customer_id, bike, job, booked_in, promised_for, completed_on, status, mechanic_id,
       labour_minutes, quote
FROM shop.repairs;

CREATE VIEW assistant.staff AS
SELECT staff_id, first_name, role, started_on
FROM shop.staff;

COMMENT ON VIEW assistant.customers IS 'People who have bought something or booked a repair. Names, emails and phones are masked.';
COMMENT ON COLUMN assistant.customers.name IS 'Masked: first name and the surname''s initial, such as "Ada S."';
COMMENT ON COLUMN assistant.customers.email IS 'Masked: the first letter and the domain, such as "a***@mail.example"';
COMMENT ON COLUMN assistant.customers.phone IS 'Masked: the last three digits hidden';
COMMENT ON COLUMN assistant.customers.postcode_area IS 'The outward code only, such as "AW1"';
COMMENT ON COLUMN assistant.customers.club_member IS 'In the Quillbrook Club (10% off parts and accessories)';
COMMENT ON COLUMN assistant.customers.marketing_opt_in IS 'Agreed to marketing emails';

COMMENT ON VIEW assistant.orders IS 'Sales in the shop, online and by phone, from December 2024.';
COMMENT ON COLUMN assistant.orders.channel IS 'shop, online or phone';
COMMENT ON COLUMN assistant.orders.status IS 'paid, refunded or cancelled';
COMMENT ON COLUMN assistant.orders.total IS 'In pounds, including VAT';

COMMENT ON VIEW assistant.order_lines IS 'The parts on each order.';
COMMENT ON COLUMN assistant.order_lines.line_total IS 'quantity × unit_price, in pounds';

COMMENT ON VIEW assistant.parts IS 'Everything the shop sells, with its price and stock.';
COMMENT ON COLUMN assistant.parts.unit_price IS 'Selling price in pounds, including VAT';
COMMENT ON COLUMN assistant.parts.stock_qty IS 'Units in stock now';

COMMENT ON VIEW assistant.repairs IS 'Workshop jobs from January 2025.';
COMMENT ON COLUMN assistant.repairs.status IS 'booked, in_progress, waiting_parts, ready or collected';
COMMENT ON COLUMN assistant.repairs.mechanic_id IS 'The staff_id of the mechanic';
COMMENT ON COLUMN assistant.repairs.quote IS 'Quoted price in pounds';

COMMENT ON VIEW assistant.staff IS 'Who works at the shop: first name and role only.';
COMMENT ON COLUMN assistant.staff.role IS 'manager, mechanic or sales';

RESET ROLE;
