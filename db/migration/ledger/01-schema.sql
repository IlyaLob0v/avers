DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'ledger') THEN
        CREATE SCHEMA ledger;
    END IF;
END $EF$;


CREATE TABLE ledger."Accounts" (
    "Id" text NOT NULL,
    "Organization" text NOT NULL,
    "SubscriberId" integer NOT NULL,
    "Agreement" text NOT NULL,
    "Service" text NOT NULL,
    "Currency" text NOT NULL,
    "Revision" bigint NOT NULL,
    CONSTRAINT "PK_Accounts" PRIMARY KEY ("Id")
);


CREATE TABLE ledger."Events" (
    "AccountId" text NOT NULL,
    "Key" text NOT NULL,
    "Kind" text NOT NULL,
    "Date" date NOT NULL,
    "Amount" numeric(20,6) NOT NULL,
    "Actor" text NOT NULL,
    "Basis" text NOT NULL,
    "Period" date,
    "Channel" text,
    "Payment" text,
    "Charge" text,
    "Receipt" text,
    "Bank" text,
    "Fee" numeric(18,2),
    "Net" numeric(18,2),
    CONSTRAINT "PK_Events" PRIMARY KEY ("AccountId", "Key"),
    CONSTRAINT positive_amount CHECK ("Amount" >= 0),
    CONSTRAINT settlement_sum CHECK ("Kind" <> 'Settlement' OR ("Fee" IS NOT NULL AND "Net" IS NOT NULL
  AND "Fee" >= 0 AND "Net" >= 0 AND "Amount" = "Fee" + "Net")),
    CONSTRAINT "FK_Events_Accounts_AccountId" FOREIGN KEY ("AccountId") REFERENCES ledger."Accounts" ("Id") ON DELETE RESTRICT
);


CREATE UNIQUE INDEX "IX_Accounts_Organization_SubscriberId_Agreement_Service" ON ledger."Accounts" ("Organization", "SubscriberId", "Agreement", "Service");


CREATE INDEX "IX_Events_AccountId_Charge" ON ledger."Events" ("AccountId", "Charge");


CREATE UNIQUE INDEX "IX_Events_AccountId_Date" ON ledger."Events" ("AccountId", "Date") WHERE "Kind" = 'Tariff';


CREATE INDEX "IX_Events_AccountId_Kind_Period" ON ledger."Events" ("AccountId", "Kind", "Period");


CREATE INDEX "IX_Events_AccountId_Payment" ON ledger."Events" ("AccountId", "Payment");


CREATE UNIQUE INDEX "IX_Events_AccountId_Period" ON ledger."Events" ("AccountId", "Period") WHERE "Kind" = 'Charge';


CREATE INDEX "IX_Events_Bank" ON ledger."Events" ("Bank") WHERE "Bank" IS NOT NULL;


CREATE UNIQUE INDEX "IX_Events_Key" ON ledger."Events" ("Key");


CREATE INDEX "IX_Events_Receipt" ON ledger."Events" ("Receipt") WHERE "Receipt" IS NOT NULL;
