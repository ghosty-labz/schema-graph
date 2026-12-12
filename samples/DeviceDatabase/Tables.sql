CREATE TABLE dbo.Merchant (
    MerchantId int NOT NULL PRIMARY KEY,
    MerchantName nvarchar(100) NOT NULL
);
GO

CREATE TABLE dbo.Device (
    DeviceId int NOT NULL PRIMARY KEY,
    MerchantId int NOT NULL REFERENCES dbo.Merchant(MerchantId),
    SerialNumber varchar(50) NOT NULL,
    FirmwareVersion varchar(20) NULL
);
