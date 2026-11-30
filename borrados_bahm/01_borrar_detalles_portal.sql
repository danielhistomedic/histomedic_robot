-- PASO 1. Ejecutar en el portal con la sincronización de la sede detenida.
-- Las huellas impiden borrar una fila que cambió desde la revisión.
USE mirtheda_bahm;

-- Exportar estos resultados como respaldo antes de ejecutar los DELETE.
SELECT * FROM tb_recibos_detalle WHERE icverecibosdetalle = 22292;
SELECT * FROM tb_notasalida_detalle WHERE icvenotasalidadetalle = 258404;

SELECT COUNT(*), COALESCE(SUM(MD5(CONCAT_WS('|',
    COALESCE(HEX(CAST(`cNumRecibo` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccvematerial` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccvealmacen` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iCantidad` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cDescripcion` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccveusuario` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`fchregistro` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccveunidad` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iCargado` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cNumLote` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`icvediarioentradas` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iAgragadoRecibo` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`icvedosis` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccveunidadrecepcion` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`fchNumLoteCaducidad` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iCosto` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iCantidadBase` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`clues` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iImporte` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccveMaterialAlmacen` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cExentoIVa` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cNumPartida` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cClaveSectorSalud` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iPUBase` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`numfactura` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ieps` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ieps_tasa` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ieps_valor` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iContabilizado` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`FolioFiscal` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`impuestos` AS BINARY)), '-')
)) = 'd86b437be90af6549873da0284b230c5'), 0)
INTO @existe_22292, @coincide_22292
FROM tb_recibos_detalle WHERE icverecibosdetalle = 22292;

SELECT COUNT(*), COALESCE(SUM(MD5(CONCAT_WS('|',
    COALESCE(HEX(CAST(`cNumNotaSalida` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccvematerial` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccvealmacen` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iCantidad` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cDescripcion` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccveusuario` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`fchregistro` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccveunidad` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iCargado` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cNumLote` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`icvediariosalidas` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iAgragadoNotaSalida` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`icvedosis` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`clues` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`icvereceta` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cCodigoBarras` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iCostoUnitario` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iImporte` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccveMaterialAlmacen` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cClaveSectorSalud` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iMedControlado` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`lote_id` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iContabilizado` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iPrecioVenta` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iContabilizadoDestino` AS BINARY)), '-')
)) = '966595e17669bbad0fb6074ac01ae7a5'), 0)
INTO @existe_258404, @coincide_258404
FROM tb_notasalida_detalle WHERE icvenotasalidadetalle = 258404;

SET @permitido = (@existe_22292 = 0 OR @coincide_22292 = 1)
              AND (@existe_258404 = 0 OR @coincide_258404 = 1);
SELECT @permitido AS prevalidacion;

DELETE FROM tb_recibos_detalle
WHERE @permitido = 1 AND icverecibosdetalle = 22292
  AND MD5(CONCAT_WS('|',
    COALESCE(HEX(CAST(`cNumRecibo` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccvematerial` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccvealmacen` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iCantidad` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cDescripcion` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccveusuario` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`fchregistro` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccveunidad` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iCargado` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cNumLote` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`icvediarioentradas` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iAgragadoRecibo` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`icvedosis` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccveunidadrecepcion` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`fchNumLoteCaducidad` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iCosto` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iCantidadBase` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`clues` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iImporte` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccveMaterialAlmacen` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cExentoIVa` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cNumPartida` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cClaveSectorSalud` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iPUBase` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`numfactura` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ieps` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ieps_tasa` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ieps_valor` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iContabilizado` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`FolioFiscal` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`impuestos` AS BINARY)), '-')
)) = 'd86b437be90af6549873da0284b230c5';
SELECT ROW_COUNT() AS borrados_22292;

DELETE FROM tb_notasalida_detalle
WHERE @permitido = 1 AND icvenotasalidadetalle = 258404
  AND MD5(CONCAT_WS('|',
    COALESCE(HEX(CAST(`cNumNotaSalida` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccvematerial` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccvealmacen` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iCantidad` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cDescripcion` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccveusuario` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`fchregistro` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccveunidad` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iCargado` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cNumLote` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`icvediariosalidas` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iAgragadoNotaSalida` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`icvedosis` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`clues` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`icvereceta` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cCodigoBarras` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iCostoUnitario` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iImporte` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`ccveMaterialAlmacen` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`cClaveSectorSalud` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iMedControlado` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`lote_id` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iContabilizado` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iPrecioVenta` AS BINARY)), '-'),
    COALESCE(HEX(CAST(`iContabilizadoDestino` AS BINARY)), '-')
)) = '966595e17669bbad0fb6074ac01ae7a5';
SELECT ROW_COUNT() AS borrados_258404;

SELECT COUNT(*) INTO @resta_22292 FROM tb_recibos_detalle WHERE icverecibosdetalle = 22292;
SELECT COUNT(*) INTO @resta_258404 FROM tb_notasalida_detalle WHERE icvenotasalidadetalle = 258404;
SELECT @resta_22292 AS recibo_restante, @resta_258404 AS salida_restante,
       IF(@permitido = 1 AND @resta_22292 = 0 AND @resta_258404 = 0,
          'BAHM_DELETE_22292_258404_OK', NULL) AS confirmacion_para_la_sede;
