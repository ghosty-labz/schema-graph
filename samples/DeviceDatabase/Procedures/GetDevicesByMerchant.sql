CREATE OR ALTER PROCEDURE [dbo].[GetDevicesByMerchant]
    @MerchantId int
AS
BEGIN
    SET NOCOUNT ON;

    SELECT d.DeviceId, d.SerialNumber, d.FirmwareVersion, m.MerchantName
    FROM dbo.Device AS d
    INNER JOIN dbo.Merchant AS m ON d.MerchantId = m.MerchantId
    WHERE d.MerchantId = @MerchantId;
END;
