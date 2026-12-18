namespace FoxyBalance.Migrations

open FluentMigrator

[<Migration(15L, "Add byintervalenddate column and CHECK constraint for interval end dates")>]
type Migration_015_AddIntervalEndDate() =
    inherit Migration()

    override this.Up() =
        // byintervalenddate is an optional, inclusive end date for ByInterval schedules
        // (scheduletype = 2). When set, the schedule stops firing after this date; the row's
        // `active` flag is untouched (expiry is a query filter, not a state change). NULL means
        // "no end date". The CHECK constraint enforces that, when present, the end date is
        // strictly after the (non-null for interval schedules) start date.
        this.Execute.Sql("""
            DO $$
                DECLARE hasColumn BOOLEAN;
                DECLARE hasConstraint BOOLEAN;
                BEGIN
                    SELECT EXISTS (SELECT 1 FROM information_schema.columns
                        WHERE table_name = 'foxybalance_recurringtransactions'
                          AND column_name = 'byintervalenddate') INTO hasColumn;

                    IF NOT hasColumn THEN
                        ALTER TABLE foxybalance_recurringtransactions
                            ADD COLUMN byintervalenddate TIMESTAMPTZ;
                    END IF;

                    SELECT EXISTS (SELECT 1 FROM pg_constraint
                        WHERE conname = 'chk_recurringtransactions_interval_enddate'
                          AND conrelid = 'foxybalance_recurringtransactions'::regclass) INTO hasConstraint;

                    IF NOT hasConstraint THEN
                        ALTER TABLE foxybalance_recurringtransactions
                            ADD CONSTRAINT chk_recurringtransactions_interval_enddate
                            CHECK (scheduletype <> 2 OR byintervalenddate IS NULL OR byintervalenddate > byintervalstartdate);
                    END IF;
                END;
            $$;
        """)

    override this.Down() =
        this.Execute.Sql("""
            DO $$
                DECLARE hasColumn BOOLEAN;
                DECLARE hasConstraint BOOLEAN;
                BEGIN
                    SELECT EXISTS (SELECT 1 FROM pg_constraint
                        WHERE conname = 'chk_recurringtransactions_interval_enddate'
                          AND conrelid = 'foxybalance_recurringtransactions'::regclass) INTO hasConstraint;

                    IF hasConstraint THEN
                        ALTER TABLE foxybalance_recurringtransactions
                            DROP CONSTRAINT chk_recurringtransactions_interval_enddate;
                    END IF;

                    SELECT EXISTS (SELECT 1 FROM information_schema.columns
                        WHERE table_name = 'foxybalance_recurringtransactions'
                          AND column_name = 'byintervalenddate') INTO hasColumn;

                    IF hasColumn THEN
                        ALTER TABLE foxybalance_recurringtransactions
                            DROP COLUMN byintervalenddate;
                    END IF;
                END;
            $$;
        """)