# Menor privilégio: duas políticas, uma para quem PUBLICA (a API) e outra para quem CONSOME (o worker).
# Anexe-as ao papel (role) de cada um: no Kubernetes da AWS (EKS), por IRSA/Pod Identity; numa máquina, ao usuário.
# A API não consegue apagar mensagens; o worker não consegue publicar pedidos novos (só mover para os erros).

data "aws_iam_policy_document" "publicar" {
  statement {
    sid       = "PublicarPedidos"
    actions   = ["sqs:SendMessage", "sqs:GetQueueUrl", "sqs:GetQueueAttributes"]
    resources = [aws_sqs_queue.ingestao.arn]
  }
}

data "aws_iam_policy_document" "consumir" {
  statement {
    sid = "ConsumirPedidos"
    actions = [
      "sqs:ReceiveMessage",
      "sqs:DeleteMessage",
      "sqs:ChangeMessageVisibility",
      "sqs:GetQueueUrl",
      "sqs:GetQueueAttributes",
    ]
    resources = [aws_sqs_queue.ingestao.arn]
  }

  statement {
    sid       = "MoverRecusadosParaErros" # pedido que nunca vai dar certo vai direto, sem esperar as tentativas
    actions   = ["sqs:SendMessage", "sqs:GetQueueUrl"]
    resources = [aws_sqs_queue.erros.arn]
  }
}

resource "aws_iam_policy" "publicar" {
  name        = "${var.prefixo}-ingestao-publicar"
  description = "AiKit: a API publica pedidos de indexação."
  policy      = data.aws_iam_policy_document.publicar.json
}

resource "aws_iam_policy" "consumir" {
  name        = "${var.prefixo}-ingestao-consumir"
  description = "AiKit: o worker consome pedidos de indexação."
  policy      = data.aws_iam_policy_document.consumir.json
}
