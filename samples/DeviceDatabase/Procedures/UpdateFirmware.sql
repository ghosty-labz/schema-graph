CREATE PROCEDURE dbo.UpdateFirmware
    @DeviceId int,
    @Version varchar(20)
AS
BEGIN
    UPDATE dbo.Device
    SET FirmwareVersion = @Version
    WHERE DeviceId = @DeviceId;
END;
