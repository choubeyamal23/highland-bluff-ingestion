CREATE TABLE projection_policy (
    singleton boolean PRIMARY KEY DEFAULT true CHECK (singleton),
    measure_year int NOT NULL,
    fingerprint text NOT NULL
);
