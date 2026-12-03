-- The demo data, made from row numbers with fixed arithmetic: no random(), so it comes out the same
-- on every run and every PostgreSQL version. Everything is made up. Names are bike-part puns,
-- phones are from Ofcom's ranges kept for drama (07700 900xxx, 01632 960xxx), emails use the
-- reserved .example domain, postcodes use the made-up AW area, and national insurance numbers use
-- the QQ prefix HMRC keeps for examples.

SET ROLE quillbrook_owner;

-- 240 customers.
INSERT INTO shop.customers
SELECT n,
       f.first_name || ' ' || s.surname,
       lower(f.first_name) || '.' || lower(s.surname) || n || '@'
           || (ARRAY['mail.example', 'post.example', 'inbox.example'])[n % 3 + 1],
       p.phone,
       date '1950-01-01' + (n * 7919) % 20000,
       (n % 90 + 1) || ' ' || (ARRAY['Mill Lane', 'Kiln Street', 'Ferry Row', 'Orchard Way', 'Tannery Close',
                                      'Weaver Street', 'Canal Walk', 'Bellfounder Road', 'Ropewalk',
                                      'Granary Court', 'Lock Keeper Lane', 'Chandlers Yard'])[n % 12 + 1],
       (ARRAY['Ashworth', 'Ashworth', 'Ashworth', 'Kilnbridge', 'Netherfold', 'Wyecombe'])[n % 6 + 1],
       'AW' || (n % 4 + 1) || ' ' || (n % 9 + 1)
           || substr('ABDEFGHJLNPQRSTUWXYZ', (n * 3) % 20 + 1, 1)
           || substr('ABDEFGHJLNPQRSTUWXYZ', (n * 7 + 11) % 20 + 1, 1),
       n % 3 = 0,
       n % 5 < 2,
       date '2019-01-07' + (n * 13) % 2500,
       CASE WHEN n % 10 = 0 THEN 'Prefers a call after 5pm on ' || p.phone END
FROM generate_series(1, 240) AS n
CROSS JOIN LATERAL (
    SELECT (ARRAY['Ada', 'Tomasz', 'Priya', 'Callum', 'Mairead', 'Joseph', 'Hannah', 'Kwame', 'Sofia', 'Ewan',
                  'Niamh', 'Daniel', 'Imogen', 'Rafael', 'Yusuf', 'Freya', 'Oskar', 'Leila', 'Bronwen', 'Mateo',
                  'Aoife', 'Dev', 'Zara', 'Felix'])[(n * 13) % 24 + 1] AS first_name
) AS f
CROSS JOIN LATERAL (
    SELECT (ARRAY['Sprocket', 'Freewheel', 'Chainring', 'Spokesworth', 'Derailleur', 'Crankshaw', 'Pedalford',
                  'Saddlebag', 'Cogsworth', 'Brakewell', 'Headset', 'Tubeless', 'Gearing', 'Handlebar',
                  'Cassette', 'Dropout', 'Kickstand', 'Mudguard', 'Pannier', 'Bottlecage'])[(n * 19 + n / 24 * 3) % 20 + 1]
               AS surname
) AS s
CROSS JOIN LATERAL (
    SELECT CASE WHEN n % 2 = 0 THEN '07700 900' ELSE '01632 960' END || lpad(n::text, 3, '0') AS phone
) AS p;

-- Nine staff. Megan, Owen and Ruth sign Quillbrook's purchase orders in paperwork's demo too.
INSERT INTO shop.staff VALUES
    (1, 'Megan',  'Hart',      'manager',  18.20, 'QQ 10 20 30 A', 'megan.hart@quillbrookcycles.example',  '2017-03-06'),
    (2, 'Owen',   'Price',     'mechanic', 15.40, 'QQ 10 20 31 B', 'owen.price@quillbrookcycles.example',  '2018-05-14'),
    (3, 'Ruth',   'Adair',     'sales',    13.10, 'QQ 10 20 32 C', 'ruth.adair@quillbrookcycles.example',  '2019-09-02'),
    (4, 'Sam',    'Spindle',   'mechanic', 14.75, 'QQ 10 20 33 D', 'sam.spindle@quillbrookcycles.example', '2020-02-17'),
    (5, 'Ifeoma', 'Rimwell',   'mechanic', 14.75, 'QQ 10 20 34 A', 'ifeoma.rimwell@quillbrookcycles.example', '2021-04-12'),
    (6, 'Jonah',  'Valvecap',  'mechanic', 13.90, 'QQ 10 20 35 B', 'jonah.valvecap@quillbrookcycles.example', '2022-08-01'),
    (7, 'Elin',   'Seatpost',  'sales',    12.85, 'QQ 10 20 36 C', 'elin.seatpost@quillbrookcycles.example', '2023-03-20'),
    (8, 'Tariq',  'Chainstay', 'mechanic', 13.60, 'QQ 10 20 37 D', 'tariq.chainstay@quillbrookcycles.example', '2024-01-08'),
    (9, 'Lucy',   'Brakepad',  'sales',    12.60, 'QQ 10 20 38 A', 'lucy.brakepad@quillbrookcycles.example', '2025-06-30');

-- 80 parts: ten kinds, each from eight made-up brands.
INSERT INTO shop.parts
SELECT (k.n - 1) * 8 + b,
       upper(left(k.category, 3)) || '-' || lpad(((k.n - 1) * 8 + b)::text, 3, '0'),
       (ARRAY['Ashworth', 'Kestrel Works', 'Millrace', 'Northfold', 'Ferrous', 'Lumen & Co', 'Hollybank',
              'Tarn'])[b] || ' ' || k.item,
       k.category,
       round(k.base * (0.8 + b * 0.1)) - 0.01,
       round((round(k.base * (0.8 + b * 0.1)) - 0.01) * (0.46 + (b % 3) * 0.05), 2),
       (((k.n - 1) * 8 + b) * 37) % 60,
       (ARRAY['Ferrous Supply Co', 'Northfold Trade', 'Millrace Distribution', 'Ashworth Wholesale'])[b % 4 + 1]
FROM (VALUES
        (1, 'tyres', 'road tyre 700x28c', 32),
        (2, 'tubes', 'inner tube 700c', 7),
        (3, 'brakes', 'disc brake pads', 18),
        (4, 'chains', '11-speed chain', 29),
        (5, 'lights', 'front light 800 lumen', 45),
        (6, 'locks', 'D-lock', 38),
        (7, 'helmets', 'commuter helmet', 55),
        (8, 'saddles', 'comfort saddle', 34),
        (9, 'tools', 'multi-tool, 15 functions', 22),
        (10, 'accessories', 'bottle cage', 12)
     ) AS k(n, category, item, base)
CROSS JOIN generate_series(1, 8) AS b;

-- 2,400 orders over two years, from 2 December 2024.
INSERT INTO shop.orders (order_id, customer_id, placed_at, channel, status, card_token)
SELECT n,
       (n * 97) % 240 + 1,
       timestamptz '2024-12-02 09:00:00+00' + make_interval(days => (n * 730) / 2400, mins => (n * 37) % 540),
       (ARRAY['shop', 'shop', 'online', 'online', 'phone'])[n % 5 + 1],
       CASE WHEN n % 25 = 0 THEN 'refunded' WHEN n % 40 = 7 THEN 'cancelled' ELSE 'paid' END,
       'tok_fake_' || left(md5('quillbrook-order-' || n), 16)
FROM generate_series(1, 2400) AS n;

-- One to four lines an order, about 6,000 in all.
INSERT INTO shop.order_lines
SELECT o.order_id, l.line_no, p.part_id, q.quantity, p.unit_price, q.quantity * p.unit_price
FROM shop.orders AS o
CROSS JOIN LATERAL generate_series(1, o.order_id % 4 + 1) AS l(line_no)
CROSS JOIN LATERAL (SELECT (o.order_id + l.line_no) % 3 + 1 AS quantity) AS q
JOIN shop.parts AS p ON p.part_id = (o.order_id * 31 + l.line_no * 17) % 80 + 1;

UPDATE shop.orders AS o
SET total = s.total
FROM (SELECT order_id, sum(line_total) AS total FROM shop.order_lines GROUP BY order_id) AS s
WHERE s.order_id = o.order_id;

-- 600 repairs from January 2025. The notes name people and give their numbers, which is why no
-- assistant view includes them.
INSERT INTO shop.repairs
SELECT n,
       c.customer_id,
       (ARRAY['Hollybank Tourer 54cm', 'Kestrel Works Gravel 56cm', 'Northfold Folding 16in', 'Tarn E-hybrid M',
              'Ferrous Fixed 58cm', 'Millrace Commuter L', 'Ashworth Kids 20in'])[(n * 3) % 7 + 1],
       j.job,
       d.booked_in,
       d.booked_in + CASE WHEN j.job = 'full service' THEN 5 ELSE 3 END,
       CASE WHEN st.status IN ('ready', 'collected') THEN d.booked_in + 1 + n % 5 END,
       st.status,
       (ARRAY[2, 4, 5, 6, 8])[n % 5 + 1],
       j.minutes,
       j.quote,
       CASE
           WHEN n % 7 = 0 THEN 'Customer asked for a text on ' || c.phone || ' when it is ready'
           WHEN n % 11 = 0 THEN 'Lives at ' || c.address_line || ', will collect after work'
       END
FROM generate_series(1, 600) AS n
JOIN shop.customers AS c ON c.customer_id = (n * 53) % 240 + 1
CROSS JOIN LATERAL (
    SELECT job, quote, minutes
    FROM (VALUES
            (1, 'basic service', 45.00, 60),
            (2, 'full service', 95.00, 150),
            (3, 'puncture repair', 12.00, 20),
            (4, 'brake bleed', 35.00, 45),
            (5, 'wheel true', 25.00, 40),
            (6, 'gear tune', 30.00, 40),
            (7, 'e-bike diagnostics', 60.00, 60),
            (8, 'chain and cassette replacement', 85.00, 50)
         ) AS jobs(k, job, quote, minutes)
    WHERE k = (n * 5) % 8 + 1
) AS j
CROSS JOIN LATERAL (SELECT date '2025-01-06' + (n * 690) / 600 AS booked_in) AS d
CROSS JOIN LATERAL (
    SELECT CASE
               WHEN d.booked_in <= date '2026-11-06' AND n % 50 = 3 THEN 'ready'
               WHEN d.booked_in <= date '2026-11-06' THEN 'collected'
               ELSE (ARRAY['booked', 'in_progress', 'waiting_parts', 'ready'])[n % 4 + 1]
           END AS status
) AS st;

INSERT INTO shop.integration_keys VALUES
    ('card_gateway', 'sk_test_fake_quillbrook_7Hq2V9xL0pRk', '2025-02-03'),
    ('courier_api', 'courier_fake_key_3mW8nD1sZ6yT', '2025-04-14'),
    ('email_service', 'es_fake_key_Q4bJ7tN2cU9e', '2026-01-19');

RESET ROLE;

ANALYZE;
