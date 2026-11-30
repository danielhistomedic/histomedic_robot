-- PASO 2. Ejecutar en 100.120.248.35 con la sincronización detenida.
-- Pegar abajo el valor de confirmacion_para_la_sede obtenido en el PASO 1.
-- Dejar la variable vacía si quedó una fila en el portal o no se obtuvo confirmación.
USE histoclin;
SET @confirmacion_portal = '';

-- Guardar estos movimientos como evidencia antes del cierre.
SELECT id, tabla_afectada, id_tabla_afectada, tipo_operacion, fecha, sinc
FROM his_replica
WHERE id IN (10100993, 10117002, 10117004, 10117007)
ORDER BY id;

UPDATE his_replica
SET sinc = 0
WHERE @confirmacion_portal = 'BAHM_DELETE_22292_258404_OK'
  AND sinc = 1
  AND tipo_operacion = 'UPDATE'
  AND (
       (id = 10100993 AND tabla_afectada = 'tb_recibos_detalle' AND id_tabla_afectada = 22292
        AND fecha = '2026-11-27 13:50:52')
    OR (tabla_afectada = 'tb_notasalida_detalle' AND id_tabla_afectada = 258404 AND (
           (id = 10117002 AND fecha = '2026-11-27 19:07:28')
        OR (id = 10117004 AND fecha = '2026-11-27 19:07:33')
        OR (id = 10117007 AND fecha = '2026-11-27 19:07:37')))
  )
  AND NOT EXISTS (SELECT 1 FROM tb_recibos_detalle WHERE icverecibosdetalle = 22292)
  AND NOT EXISTS (SELECT 1 FROM tb_notasalida_detalle WHERE icvenotasalidadetalle = 258404);

SELECT ROW_COUNT() AS movimientos_cerrados;
SELECT id, tabla_afectada, id_tabla_afectada, tipo_operacion, sinc
FROM his_replica
WHERE id IN (10100993, 10117002, 10117004, 10117007)
ORDER BY id;
